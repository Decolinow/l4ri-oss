using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Prices a generation call (image, speech, transcription, video, avatar, ...) with the price in force for the model:
/// an administrator's override first, then the bundled catalog, through the same provider and model matching rules as
/// chat and embedding pricing (provider alias, vendor prefix ignored, inference-profile prefixes part of the identity,
/// exact id first). The formula per kind is <see cref="MediaCostFormula"/>; the units each kind can use are
/// <see cref="Lari.AI.Core.Billing.Catalog.PricingKindUnits"/>.
/// </summary>
public interface IMediaCostService
{
    /// <summary>
    /// The cost of one call, or an unpriced result with the reason (no price known for the model, an unusable unit, a
    /// quantity the call did not report). An unknown price is never reported as zero.
    /// </summary>
    Task<MediaCostResult> CostAsync(
        string kind,
        string providerName,
        string? modelId,
        MediaUsageMeasure measure,
        CancellationToken cancellationToken = default);
}

/// <summary>Who a generation call belongs to, and the key that makes recording it idempotent.</summary>
public sealed record GenerationUsageAttribution(
    string TenantId,
    string? UserId = null,
    string? SessionId = null,
    string? AgentId = null,
    string? RunId = null,
    string? IdempotencyKey = null,
    DateTimeOffset? Timestamp = null);

/// <summary>
/// Costs a finished generation call with <see cref="IMediaCostService"/> and writes one
/// <see cref="GenerationUsageRecord"/> per billed unit to <see cref="IGenerationUsageStore"/>. A call that cannot be
/// priced writes one row flagged <see cref="GenerationUsageRecord.Unpriced"/> (unknown cost, counted by no budget) and returns
/// the reason so the caller can surface it.
/// </summary>
public interface IGenerationUsageRecorder
{
    /// <summary>
    /// Prices a media call and records its usage. An unpriced call is recorded as unpriced, not as free.
    /// </summary>
    Task<MediaCostResult> RecordAsync(
        string kind,
        string providerName,
        string? modelId,
        MediaUsageMeasure measure,
        GenerationUsageAttribution attribution,
        CancellationToken cancellationToken = default);
}
