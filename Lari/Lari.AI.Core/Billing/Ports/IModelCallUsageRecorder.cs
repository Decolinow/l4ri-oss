using Lari.AI.Core.Billing.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Records the usage of a supporting model call (HyDE query expansion, reranking, graph entity extraction) in the usage ledger
/// so it counts toward budgets and analytics. The call is attributed to the ambient <see cref="ModelCallUsageScope"/>; outside a
/// scope there is no tenant to bill and nothing is recorded. Recording must never fail the operation that made the call.
/// </summary>
public interface IModelCallUsageRecorder
{
    /// <summary>
    /// The budget gate of a supporting model call, taken BEFORE the call is made: it holds <paramref name="estimatedTokens"/>
    /// against the budgets that apply to the ambient <see cref="ModelCallUsageScope"/> and throws <see cref="SupportingCallBlockedException"/>
    /// when a budget is used up or the estimate does not fit. The caller disposes the returned hold after <see cref="RecordAsync(EmbeddingUsagePurpose, string, string, UsageDetails, CancellationToken)"/>, so the hold
    /// gives way to the recorded usage. Outside a scope there is no tenant and nothing is held. A failure of the budget machinery itself never
    /// blocks the call. The default holds nothing.
    /// </summary>
    ValueTask<IAsyncDisposable> BeginCallAsync(
        EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IAsyncDisposable>(NoHold.Instance);

    /// <summary>The hold of a call nothing was held for.</summary>
    public sealed class NoHold : IAsyncDisposable
    {
        /// <summary>The shared instance.</summary>
        public static NoHold Instance { get; } = new();

        /// <summary>Does nothing.</summary>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Records one model call. A <c>null</c> <paramref name="usage"/>, or one without token counts, is recorded as
    /// "unavailable" with zero tokens and no cost (unknown usage is never presented as free), unless the caller gives a
    /// <see cref="UsageSizeHint"/>: then the tokens are estimated and the row is flagged estimated.
    /// </summary>
    ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose,
        string? provider,
        string? model,
        UsageDetails? usage,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records one model call served in <paramref name="serviceTier"/>, the tier the provider resolved
    /// (<see cref="PricingServiceTiers.NoteKey"/> of the response). The tier selects the price and is stored on the row; a tier with no
    /// known price makes the call unpriced. The default ignores the tier and records like the overload without it.
    /// </summary>
    ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose,
        string? provider,
        string? model,
        UsageDetails? usage,
        string? serviceTier,
        CancellationToken cancellationToken = default)
        => RecordAsync(purpose, provider, model, usage, cancellationToken);

    /// <summary>
    /// Records one model call and, when the provider reported no token counts, estimates them from <paramref name="sizeHint"/>
    /// (about four characters per token) so the call counts toward budgets; the row is flagged estimated. A call that reported usage
    /// ignores the hint. The default ignores the hint and records like the overload without it.
    /// </summary>
    ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose,
        string? provider,
        string? model,
        UsageDetails? usage,
        string? serviceTier,
        UsageSizeHint? sizeHint,
        CancellationToken cancellationToken = default)
        => RecordAsync(purpose, provider, model, usage, serviceTier, cancellationToken);
}
