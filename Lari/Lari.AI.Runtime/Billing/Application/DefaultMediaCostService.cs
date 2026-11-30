using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// <see cref="IMediaCostService"/> over <see cref="IPricingSourceService.ResolveUnitPricesAsync"/>: the same override-first
/// resolver chat and embeddings use (administrator override, then the verified catalog entry, matched by provider alias
/// and model id with vendor prefixes ignored and inference-profile prefixes kept), priced with <see cref="MediaCostFormula"/>.
/// </summary>
public sealed class DefaultMediaCostService : IMediaCostService
{
    private readonly IPricingSourceService? _prices;
    private readonly ILogger? _logger;

    /// <summary>Creates the service from the price source.</summary>
    public DefaultMediaCostService(IPricingSourceService? prices, ILogger<DefaultMediaCostService>? logger = null)
    {
        _prices = prices;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<MediaCostResult> CostAsync(
        string kind,
        string providerName,
        string? modelId,
        MediaUsageMeasure measure,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ArgumentNullException.ThrowIfNull(measure);
        if (!PricingKinds.All.Contains(kind)) return Unpriced(kind, providerName, modelId, $"'{kind}' is not a known model kind.");
        if (!PricingKindUnits.IsMedia(kind)) return Unpriced(kind, providerName, modelId, $"A {kind} call is priced by tokens, not as media.");
        if (string.IsNullOrWhiteSpace(modelId)) return Unpriced(kind, providerName, modelId, "The result carries no model id, so no price can be looked up.");
        if (_prices is null) return Unpriced(kind, providerName, modelId, "No pricing service is registered.");

        var resolution = await _prices.ResolveUnitPricesAsync(providerName, modelId, cancellationToken).ConfigureAwait(false);
        if (resolution is null) return Unpriced(kind, providerName, modelId, "No price is known for the model (no override and no verified catalog entry).");

        var result = MediaCostFormula.Compute(kind, providerName, resolution.Prices, resolution.Currency, resolution.Source, measure);
        return result.IsPriced ? result : Unpriced(kind, providerName, modelId, result.UnpricedReason!);
    }

    private MediaCostResult Unpriced(string kind, string provider, string? modelId, string reason)
    {
        _logger?.LogWarning("The {Kind} usage of {Provider}/{Model} has no cost: {Reason}", kind, provider, modelId, reason);
        return MediaCostResult.Unpriced(reason);
    }
}

/// <summary>
/// <see cref="IGenerationUsageRecorder"/>: prices a finished call with <see cref="IMediaCostService"/> and appends one
/// <see cref="GenerationUsageRecord"/> per billed unit (idempotency key <c>{key}#{unit}</c>, so a retried job never
/// records its cost twice). A call that cannot be priced is recorded as one unpriced row (key <c>{key}#unpriced</c>).
/// </summary>
public sealed class DefaultGenerationUsageRecorder : IGenerationUsageRecorder
{
    private readonly IMediaCostService _costs;
    private readonly IGenerationUsageStore _store;
    private readonly TimeProvider _time;

    /// <summary>Creates the recorder from the media cost service and the generation usage store.</summary>
    public DefaultGenerationUsageRecorder(IMediaCostService costs, IGenerationUsageStore store, TimeProvider? time = null)
    {
        _costs = costs;
        _store = store;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<MediaCostResult> RecordAsync(
        string kind,
        string providerName,
        string? modelId,
        MediaUsageMeasure measure,
        GenerationUsageAttribution attribution,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(attribution.TenantId);
        var result = await _costs.CostAsync(kind, providerName, modelId, measure, cancellationToken).ConfigureAwait(false);
        var timestamp = attribution.Timestamp ?? _time.GetUtcNow();
        if (result.Cost is not { } cost)
        {
            // A call that cannot be priced is kept as a row with an unknown cost (never zero, never silently dropped): analytics counts it as
            // unpriced, no budget counts it, and the Pricing screen lists its model so an administrator can price it.
            await _store.RecordAsync(
                GenerationUsageRecord.ForUnpriced(
                    Guid.NewGuid(),
                    attribution.TenantId,
                    kind,
                    providerName,
                    modelId,
                    result.UnpricedReason ?? "No price is known for the call.",
                    attribution.UserId,
                    attribution.SessionId,
                    timestamp,
                    attribution.AgentId,
                    attribution.RunId,
                    string.IsNullOrWhiteSpace(attribution.IdempotencyKey) ? null : $"{attribution.IdempotencyKey}#unpriced"),
                cancellationToken).ConfigureAwait(false);
            return result;
        }

        foreach (var item in cost.Items)
        {
            var unit = item.Operation[(item.Operation.IndexOf(':') + 1)..];
            await _store.RecordAsync(
                new GenerationUsageRecord(
                    Guid.NewGuid(),
                    attribution.TenantId,
                    item,
                    attribution.UserId,
                    attribution.SessionId,
                    timestamp,
                    attribution.AgentId,
                    modelId,
                    attribution.RunId,
                    string.IsNullOrWhiteSpace(attribution.IdempotencyKey) ? null : $"{attribution.IdempotencyKey}#{unit}"),
                cancellationToken).ConfigureAwait(false);
        }

        return result;
    }
}
