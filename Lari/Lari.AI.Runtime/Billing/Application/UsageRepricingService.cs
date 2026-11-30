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
/// call without usage and an unpriced-generation row are not touched; generation rows are never repriced. The ledger is read by keyset
/// in pages of 1,000 and rewritten in batches, so memory does not grow with the interval.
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

    /// <summary>Creates the service.</summary>
    public UsageRepricingService(
        IEmbeddingUsageStore? ledger,
        IEmbeddingPricingService? embeddingPricing,
        IPricingService? pricing,
        ICostCalculator? calculator,
        IUsageRollupStore? rollups = null,
        ISecurityAuditStore? audit = null,
        TimeProvider? time = null,
        IUsageExportStateStore? exportState = null)
    {
        _exportState = exportState;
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

                var (cost, currency) = await PriceAsync(row, cancellationToken);
                if (cost is null || (cost == row.Cost && string.Equals(currency, string.IsNullOrWhiteSpace(row.Currency) ? UsageRollupRow.DefaultCurrency : row.Currency.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    // No price now keeps the recorded cost; an equal price changes nothing.
                    if (cost is null) skipped++;
                    continue;
                }

                changed++;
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

        if (!dryRun)
        {
            if (pending.Count > 0) await _ledger.UpdateCostsAsync(tenantId, pending, now, cancellationToken);
            // The changed days are read raw (and re-exported) until the job rebuilds them from the new costs.
            if (days.Count > 0 && _rollups is not null) await _rollups.MarkDirtyAsync(tenantId, days, cancellationToken);
            // The exported files carry the old costs: the next export run writes these days again as a new manifest version.
            if (days.Count > 0 && _exportState is not null) await _exportState.InvalidateDaysAsync(tenantId, days, cancellationToken);
            await AuditAsync(tenantId, userId, since, until, rows, changed, days.Count, now, cancellationToken);
        }

        return new UsageRepriceResult(UsageRepriceOutcome.Done, rows, changed, skipped, unavailable, days.Count, dryRun);
    }

    private static UsageRepriceResult Refused(UsageRepriceOutcome outcome, bool dryRun, string message)
        => new(outcome, 0, 0, 0, 0, 0, dryRun, message);

    /// <summary>The cost and currency the row has at today's prices, or null cost when no price exists (the stored cost is kept).</summary>
    private async Task<(decimal? Cost, string? Currency)> PriceAsync(EmbeddingUsageRecord row, CancellationToken cancellationToken)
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
            var price = await _embeddingPricing.GetPricingAsync(provider, model, cancellationToken);
            return price is null ? (null, null) : (price.PricePer1M / 1_000_000m * row.Tokens, price.Currency);
        }

        if (_pricing is null || _calculator is null) return (null, null);
        // The row is repriced at the price of the tier it was served in; a tier with no price keeps the recorded cost.
        var pricing = (await _pricing.GetPricingAsync(provider, model, cancellationToken))?.ForServiceTier(row.ServiceTier);
        if (pricing is null) return (null, null);
        var usage = new TokenUsage(
            row.InputTokens ?? 0, row.OutputTokens ?? 0, row.CacheReadTokens, row.CacheWriteTokens, row.ReasoningTokens, row.CacheWrite1hTokens);
        return (_calculator.Calculate(usage, pricing), pricing.Currency);
    }

    private async Task AuditAsync(
        string tenantId, string? userId, DateOnly since, DateOnly until, long rows, long changed, int days, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_audit is null) return;
        var detail = JsonSerializer.Serialize(new
        {
            since = since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            until = until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            rows,
            changed,
            days
        });
        await _audit.RecordAsync(
            new SecurityAuditEntry(Guid.NewGuid(), tenantId, userId, "usage-reprice", SecurityAuditAction.UsageRepriced, detail, now),
            cancellationToken);
    }
}
