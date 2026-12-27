using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The manual repricing of the token rows of the usage ledger: rows of the embedding purposes are priced
/// with <see cref="IEmbeddingPricingService"/> (tokens x price per 1M), rows of the chat and supporting-call purposes with
/// <see cref="ICostCalculator"/> over <see cref="IPricingService"/>. A row for which no price exists now keeps its stored cost; a row of a
/// call without usage and an unpriced-generation row are not touched; an unpriced generation row is priced only when it kept its measures; a priced generation row is never repriced. The ledger is read by keyset
/// in pages of 1,000 and rewritten in batches, so memory does not grow with the interval. The price of a model is resolved once per run, not once per row, and a run that fails after it rewrote costs still marks the days it touched as dirty.
/// </summary>
public sealed class UsageRepricingService : IUsageRepricingService
{
    private const int PageSize = 1000;

    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IEmbeddingPricingService? _embeddingPricing;
    private readonly IPricingService? _pricing;
    private readonly ICostCalculator? _calculator;
    private readonly IUsageRollupStore? _rollups;
    private readonly ISecurityAuditStore? _audit;
    private readonly TimeProvider _time;
    private readonly IUsageExportStateStore? _exportState;
    private readonly IGenerationUsageStore? _generation;
    private readonly IMediaCostService? _media;

    /// <summary>Creates the service.</summary>
    public UsageRepricingService(
        IEmbeddingUsageStore? ledger,
        IEmbeddingPricingService? embeddingPricing,
        IPricingService? pricing,
        ICostCalculator? calculator,
        IUsageRollupStore? rollups = null,
        ISecurityAuditStore? audit = null,
        TimeProvider? time = null,
        IUsageExportStateStore? exportState = null,
        IGenerationUsageStore? generation = null,
        IMediaCostService? media = null)
    {
        _exportState = exportState;
        _generation = generation;
        _media = media;
        _ledger = ledger;
        _embeddingPricing = embeddingPricing;
        _pricing = pricing;
        _calculator = calculator;
        _rollups = rollups;
        _audit = audit;
        _time = time ?? TimeProvider.System;
    }

    private static bool IsEmbeddingPurpose(EmbeddingUsagePurpose purpose)
        => purpose is EmbeddingUsagePurpose.MemoryWrite or EmbeddingUsagePurpose.MemorySearch
            or EmbeddingUsagePurpose.RagIngest or EmbeddingUsagePurpose.RagSearch or EmbeddingUsagePurpose.Chunking;

    /// <inheritdoc />
    public async ValueTask<UsageRepriceResult> RepriceAsync(
        string tenantId, string? userId, DateOnly since, DateOnly until, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (_ledger is null)
        {
            return Refused(UsageRepriceOutcome.NoStore, dryRun, "This host has no usage ledger store, so there is nothing to reprice.");
        }

        if (until < since || until.DayNumber - since.DayNumber + 1 > IUsageRepricingService.MaxDays)
        {
            return Refused(
                UsageRepriceOutcome.IntervalTooLong, dryRun,
                $"The interval must be from 1 to {IUsageRepricingService.MaxDays} days, and 'since' must not be after 'until'.");
        }

        if (_rollups is not null
            && (await _rollups.GetTenantStateAsync(tenantId, cancellationToken)).RawPurgedBefore is { } purged
            && since < purged)
        {
            return Refused(
                UsageRepriceOutcome.BeforeRawPurge, dryRun,
                $"The raw rows before {purged:yyyy-MM-dd} were deleted by the retention, so those days cannot be repriced.");
        }

        var from = UsageRollupBuilder.StartOf(since);
        var to = UsageRollupBuilder.StartOf(until.AddDays(1)); // exclusive
        var now = _time.GetUtcNow();
        var pending = new List<UsageCostUpdate>(PageSize);
        var days = new HashSet<DateOnly>();
        long rows = 0, changed = 0, skipped = 0, unavailable = 0;
        var deltas = new Dictionary<(string Provider, string Model, string Currency), (long Rows, decimal Before, decimal After)>();

        var prices = new PriceCache();
        long generationPriced;
        try
        {
            UsagePageCursor? cursor = null;
            for (;;)
            {
                var page = await _ledger.ListPageAsync(tenantId, from, to.AddTicks(-1), cursor, PageSize, cancellationToken);
                foreach (var row in page)
                {
                    rows++;
                    if (row.UsageUnavailable)
                    {
                        unavailable++;
                        continue;
                    }

                    if (row.Purpose == EmbeddingUsagePurpose.GenerationUnpriced)
                    {
                        skipped++;
                        continue;
                    }

                    var (cost, currency) = await PriceAsync(row, prices, cancellationToken);
                    if (cost is null || (cost == row.Cost && string.Equals(currency, string.IsNullOrWhiteSpace(row.Currency) ? UsageRollupRow.DefaultCurrency : row.Currency.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        // No price now keeps the recorded cost; an equal price changes nothing.
                        if (cost is null) skipped++;
                        continue;
                    }

                    changed++;
                    var rowCurrency = string.IsNullOrWhiteSpace(row.Currency) ? UsageRollupRow.DefaultCurrency : row.Currency.Trim();
                    var deltaKey = (row.ModuleName ?? string.Empty, row.Model ?? string.Empty, rowCurrency.ToUpperInvariant());
                    var delta = deltas.GetValueOrDefault(deltaKey);
                    // A row whose currency changes is counted under its old currency: the money is only comparable inside one.
                    deltas[deltaKey] = (delta.Rows + 1, delta.Before + (row.Cost ?? 0m), delta.After + cost.Value);
                    days.Add(UsageRollupFold.DayOf(row.Timestamp));
                    if (!dryRun)
                    {
                        pending.Add(new UsageCostUpdate(row.Id, cost, currency));
                        if (pending.Count >= PageSize)
                        {
                            await _ledger.UpdateCostsAsync(tenantId, pending, now, cancellationToken);
                            pending.Clear();
                        }
                    }
                }

                if (page.Count < PageSize) break;
                cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
            }

            generationPriced = await PriceGenerationAsync(tenantId, from, to, dryRun, days, cancellationToken);
            if (!dryRun && pending.Count > 0) await _ledger.UpdateCostsAsync(tenantId, pending, now, cancellationToken);
        }
        catch (Exception) when (!dryRun)
        {
            // Costs may already be rewritten (a flushed batch, or the batch that failed half way): their days must not stay clean and exported.
            await MarkDaysAsync(tenantId, days, CancellationToken.None);
            throw;
        }

        if (!dryRun)
        {
            await MarkDaysAsync(tenantId, days, cancellationToken);
        }

        var byModel = deltas
            .OrderBy(pair => pair.Key.Provider, StringComparer.Ordinal).ThenBy(pair => pair.Key.Model, StringComparer.Ordinal)
            .Select(pair => new UsageRepriceModelDelta(
                pair.Key.Provider, pair.Key.Model, pair.Key.Currency, pair.Value.Rows, pair.Value.Before, pair.Value.After))
            .ToArray();
        if (!dryRun)
        {
            await AuditAsync(tenantId, userId, since, until, rows, changed, days.Count, byModel, now, cancellationToken);
        }

        return new UsageRepriceResult(
            UsageRepriceOutcome.Done, rows, changed, skipped, unavailable, days.Count, dryRun, null,
            byModel.Sum(item => item.CostBefore), byModel.Sum(item => item.CostAfter), generationPriced, byModel);
    }

    /// <summary>
    /// Prices the generation rows that were stored without a price, from the measures their row kept. A row without measures (written before the
    /// field existed) stays unpriced. Returns how many rows got a price (a dry run counts them without writing).
    /// </summary>
    private async Task<long> PriceGenerationAsync(
        string tenantId, DateTimeOffset from, DateTimeOffset toExclusive, bool dryRun, HashSet<DateOnly> days, CancellationToken cancellationToken)
    {
        if (_generation is null || _media is null) return 0;
        long priced = 0;
        UsagePageCursor? cursor = null;
        for (;;)
        {
            var page = await _generation.ListPageAsync(tenantId, from, toExclusive.AddTicks(-1), cursor, PageSize, cancellationToken);
            foreach (var row in page)
            {
                if (!row.Unpriced || row.Measure is null) continue;
                var kind = row.LineItem.Operation;
                var result = await _media.CostAsync(kind, row.LineItem.ProviderName, row.ModelId, row.Measure, cancellationToken);
                if (result.Cost is not { } cost) continue;
                if (!dryRun)
                {
                    var baseKey = row.IdempotencyKey is { } key && key.EndsWith("#unpriced", StringComparison.Ordinal)
                        ? key[..^"#unpriced".Length]
                        : null;
                    var replacements = cost.Items
                        .Select(item => new GenerationUsageRecord(
                            Guid.NewGuid(), row.TenantId, item, row.UserId, row.SessionId, row.Timestamp, row.AgentId, row.ModelId, row.RunId,
                            baseKey is null ? null : $"{baseKey}#{item.Operation[(item.Operation.IndexOf(':') + 1)..]}",
                            Measure: row.Measure, Variant: row.Variant ?? row.Measure.Variant))
                        .ToArray();
                    if (!await _generation.ReplaceUnpricedAsync(tenantId, row.Id, replacements, cancellationToken)) continue;
                }

                priced++;
                days.Add(UsageRollupFold.DayOf(row.Timestamp));
            }

            if (page.Count < PageSize) break;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }

        return priced;
    }

    /// <summary>Marks the days dirty and drops their exported files; swallows nothing on the normal path, and never hides the first failure on the failing path.</summary>
    private async Task MarkDaysAsync(string tenantId, HashSet<DateOnly> days, CancellationToken cancellationToken)
    {
        if (days.Count == 0) return;
        // The changed days are read raw (and re-exported) until the job rebuilds them from the new costs.
        if (_rollups is not null) await _rollups.MarkDirtyAsync(tenantId, days, cancellationToken);
        // The exported files carry the old costs: the next export run writes these days again as a new manifest version.
        if (_exportState is not null) await _exportState.InvalidateDaysAsync(tenantId, days, cancellationToken);
    }

    private static UsageRepriceResult Refused(UsageRepriceOutcome outcome, bool dryRun, string message)
        => new(outcome, 0, 0, 0, 0, 0, dryRun, message);

    /// <summary>The cost and currency the row has at today's prices, or null cost when no price exists (the stored cost is kept).</summary>
    private async Task<(decimal? Cost, string? Currency)> PriceAsync(EmbeddingUsageRecord row, PriceCache prices, CancellationToken cancellationToken)
    {
        var provider = row.ModuleName ?? string.Empty;
        var model = row.Model ?? string.Empty;
        if (provider.Length == 0 || model.Length == 0)
        {
            return (null, null);
        }

        if (IsEmbeddingPurpose(row.Purpose))
        {
            if (_embeddingPricing is null) return (null, null);
            var price = await prices.EmbeddingAsync(_embeddingPricing, provider, model, cancellationToken);
            return price is null ? (null, null) : (price.PricePer1M / 1_000_000m * row.Tokens, price.Currency);
        }

        if (_pricing is null || _calculator is null) return (null, null);
        // The row is repriced at the price of the tier it was served in; a tier with no price keeps the recorded cost.
        // The price that was in force on the day of the row, not today's: a price change must not rewrite the rows that came before it.
        var pricing = (await prices.ChatAsync(_pricing, provider, model, cancellationToken))
            ?.AtDate(UsageRollupFold.DayOf(row.Timestamp))
            .ForServiceTier(row.ServiceTier);
        if (pricing is null) return (null, null);
        var usage = new TokenUsage(
            row.InputTokens ?? 0, row.OutputTokens ?? 0, row.CacheReadTokens, row.CacheWriteTokens, row.ReasoningTokens, row.CacheWrite1hTokens);
        var cost = _calculator.Calculate(usage, pricing);
        // A container is billed apart from the tokens, so a new token price does not remove it.
        if (row.ServerToolCost is { } outsideTokens && string.Equals(pricing.Currency, "USD", StringComparison.OrdinalIgnoreCase))
        {
            cost += outsideTokens;
        }

        return (cost, pricing.Currency);
    }

    /// <summary>The prices of one run: each provider and model is resolved once, however many rows it has.</summary>
    private sealed class PriceCache
    {
        private readonly Dictionary<(string Provider, string Model), EmbeddingPricing?> _embedding = new();
        private readonly Dictionary<(string Provider, string Model), ModelPricing?> _chat = new();

        public async Task<EmbeddingPricing?> EmbeddingAsync(IEmbeddingPricingService service, string provider, string model, CancellationToken cancellationToken)
        {
            if (_embedding.TryGetValue((provider, model), out var known)) return known;
            return _embedding[(provider, model)] = await service.GetPricingAsync(provider, model, cancellationToken);
        }

        public async Task<ModelPricing?> ChatAsync(IPricingService service, string provider, string model, CancellationToken cancellationToken)
        {
            if (_chat.TryGetValue((provider, model), out var known)) return known;
            return _chat[(provider, model)] = await service.GetPricingAsync(provider, model, cancellationToken);
        }
    }

    private async Task AuditAsync(
        string tenantId, string? userId, DateOnly since, DateOnly until, long rows, long changed, int days,
        IReadOnlyList<UsageRepriceModelDelta> byModel, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_audit is null) return;
        // The money before and after, per currency: the previous costs are overwritten in the rows, so the audit entry is where they stay.
        var totals = byModel
            .GroupBy(item => item.Currency, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new { currency = group.Key, costBefore = group.Sum(item => item.CostBefore), costAfter = group.Sum(item => item.CostAfter) })
            .ToArray();
        var detail = JsonSerializer.Serialize(new
        {
            since = since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            until = until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            rows,
            changed,
            days,
            totals
        });
        await _audit.RecordAsync(
            new SecurityAuditEntry(Guid.NewGuid(), tenantId, userId, "usage-reprice", SecurityAuditAction.UsageRepriced, detail, now),
            cancellationToken);
    }
}
