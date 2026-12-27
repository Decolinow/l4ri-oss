namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Durable tenant-scoped ledger row for one successful creative generation call. A call that could not be priced is kept as a row with
/// <see cref="Unpriced"/> set: its <see cref="LineItem"/> carries the kind as operation and zero units and cost (so every sum over
/// <c>LineItem.TotalCost</c> stays valid and counts nothing), but its <see cref="Cost"/> is <see langword="null"/>: unknown, never free.
/// </summary>
/// <param name="ModelId">The model that produced the cost.</param>
/// <param name="RunId">The run that requested the generation, when there is one.</param>
/// <param name="Unpriced">True when no price was known for the call: the cost is unknown.</param>
/// <param name="Measure">What the call reported (seconds, images, characters, ...), so a row that had no price can be priced later; <see langword="null"/> on rows written before the field existed, which cannot be repriced.</param>
/// <param name="UnpricedReason">Why the call could not be priced (no price for the model, a quantity the call did not report, ...).</param>
/// <param name="Variant">The normalized pricing variant the request asked for (resolution, audio, batch: <c>1080p+audio</c>, <c>2k</c>, <c>1k+batch</c>); <see langword="null"/> when it named none.</param>
/// <param name="IdempotencyKey">
/// Makes the record writable exactly once: a second record with the same tenant and key is ignored by the
/// store. A blank key means no key. The key is scoped to the tenant.
/// </param>
public sealed record GenerationUsageRecord(
    Guid Id,
    string TenantId,
    GenerationUsageLineItem LineItem,
    string? UserId = null,
    string? SessionId = null,
    DateTimeOffset Timestamp = default,
    string? AgentId = null,
    string? ModelId = null,
    string? RunId = null,
    string? IdempotencyKey = null,
    bool Unpriced = false,
    string? UnpricedReason = null,
    MediaUsageMeasure? Measure = null,
    string? Variant = null)
{
    /// <summary>The cost of the row, or <see langword="null"/> when the call is <see cref="Unpriced"/>.</summary>
    public decimal? Cost => Unpriced ? null : LineItem.TotalCost;

    /// <summary>The row of a call that could not be priced, in the operation <paramref name="kind"/>.</summary>
    public static GenerationUsageRecord ForUnpriced(
        Guid id,
        string tenantId,
        string kind,
        string providerName,
        string? modelId,
        string reason,
        string? userId = null,
        string? sessionId = null,
        DateTimeOffset timestamp = default,
        string? agentId = null,
        string? runId = null,
        string? idempotencyKey = null,
        MediaUsageMeasure? measure = null)
        => new(
            id, tenantId, new GenerationUsageLineItem(kind, providerName, 0m, 0m, 0m), userId, sessionId, timestamp, agentId, modelId, runId,
            idempotencyKey, Unpriced: true, UnpricedReason: reason, Measure: measure, Variant: measure?.Variant);

    /// <summary>The record time, or the current time when the record has none.</summary>
    public DateTimeOffset CreatedAt => Timestamp == default ? DateTimeOffset.UtcNow : Timestamp;
}
