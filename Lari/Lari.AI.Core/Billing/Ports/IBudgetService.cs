using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Evaluates budgets for a tenant and refuses usage when one is exceeded.</summary>
public interface IBudgetService
{
    /// <summary>
    /// Returns the status of the budget that applies to the tenant, optionally narrowed to a user and an agent.
    /// </summary>
    Task<BudgetStatus> GetStatusAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Computes <see cref="BudgetStatus"/> for every active budget of the
    /// tenant (unlike <see cref="GetStatusAsync"/>, which collapses to the
    /// single most-restrictive status for one caller scope). Used by the
    /// admin budget-progress report.
    /// </summary>
    Task<IReadOnlyList<BudgetStatus>> GetStatusesAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The lowest remaining room among the active, limited budgets that apply to the caller, for a CLI attempt that derives its
    /// cap from the budget. The default reads <see cref="GetStatusesAsync"/>; an implementation that tracks in-flight holds
    /// subtracts them from the token headroom.
    /// </summary>
    async ValueTask<BudgetHeadroom> GetHeadroomAsync(
        string tenantId, string? userId, string? agentId, CancellationToken cancellationToken = default) =>
        BudgetHeadroom.From(await GetStatusesAsync(tenantId, cancellationToken), userId, agentId);

    /// <summary>
    /// What the scope of <paramref name="budget"/> used in its current period; the budget does not have to be stored. Null when the
    /// implementation cannot tell, which a caller enforcing a limit has to treat as over it.
    /// </summary>
    ValueTask<decimal?> GetUsageAsync(LariBudget budget, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<decimal?>(null);

    /// <summary>Tokens currently held by calls in flight (on every replica that shares the hold store) that count against <paramref name="budget"/>; 0 when not tracked.</summary>
    ValueTask<long> GetHeldTokensAsync(LariBudget budget, CancellationToken cancellationToken = default) => ValueTask.FromResult(0L);

    /// <summary>The USD currently held by calls in flight that count against <paramref name="budget"/>; 0 when not tracked.</summary>
    ValueTask<decimal> GetHeldAmountAsync(LariBudget budget, CancellationToken cancellationToken = default) => ValueTask.FromResult(0m);

    /// <summary>
    /// Throws a <see cref="LariException"/> (budget exceeded) when a budget that applies to the tenant, user and agent is already used up.
    /// </summary>
    Task ValidateAccessAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enforces <c>MaxTokensPerConversation</c> limits: throws
    /// <see cref="LariException"/> (BudgetExceeded) when the session's
    /// accumulated tokens breach any applicable per-conversation limit.
    /// Called whenever a usage event accumulates into a session.
    /// </summary>
    ValueTask ValidateConversationUsageAsync(
        string tenantId,
        string? userId,
        string? agentId,
        int conversationTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enforces <c>MaxTokensPerEmbedding</c> limits: throws
    /// <see cref="LariException"/> (BudgetExceeded) when the token count of one
    /// embedding provider call breaches any applicable per-embedding limit. A call
    /// is one batch (RAG ingestion embeds up to 64 chunks per call), not one chunk.
    /// Called from <c>IEmbeddingUsageTracker.TrackAsync</c> after the call was
    /// recorded, because the provider has already billed it.
    /// </summary>
    ValueTask ValidateEmbeddingUsageAsync(
        string tenantId,
        string? userId,
        string? agentId,
        int embeddingTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Holds <paramref name="estimatedTokens"/> against every active token budget that applies to the caller, before
    /// the model call is made. Throws <see cref="LariException"/> (BudgetExceeded) when committed usage plus
    /// outstanding reservations plus the estimate would exceed a budget. The caller releases the reservation when the
    /// call ends, whether it succeeded or failed; the usage is recorded separately by the usage store.
    /// </summary>
    ValueTask<BudgetReservation> ReserveTokensAsync(
        string tenantId,
        string? userId,
        string? agentId,
        long estimatedTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Holds the largest amount up to <paramref name="requestedTokens"/> that fits under the tightest applicable token budget, at least
    /// <paramref name="minimumTokens"/>, for a CLI attempt that derives its allowance from the budget. The returned reservation's
    /// <see cref="BudgetReservation.Tokens"/> is the granted amount. The hold lapses after <paramref name="ttl"/> when nobody releases it.
    /// Throws <see cref="LariException"/> (BudgetExceeded) when even the minimum does not fit.
    /// </summary>
    ValueTask<BudgetReservation> ReserveUpToAsync(
        string tenantId,
        string? userId,
        string? agentId,
        long requestedTokens,
        long minimumTokens,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>The USD twin of <see cref="ReserveUpToAsync"/>: holds up to <paramref name="requested"/> USD against the USD budgets.</summary>
    ValueTask<GenerationBudgetReservation> ReserveUsdUpToAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal requested,
        decimal minimum,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a reservation returned by <see cref="ReserveTokensAsync"/>. Releasing twice is harmless. With
    /// <see cref="BudgetReleaseMode.KeepUntilExpiry"/> the hold is extended instead of dropped (the call's usage is parked in the ledger
    /// outbox and cannot be read yet).
    /// </summary>
    ValueTask ReleaseReservationAsync(BudgetReservation reservation, BudgetReleaseMode mode, CancellationToken cancellationToken = default);

    /// <summary>Releases a reservation whose usage is on the ledger (<see cref="BudgetReleaseMode.Committed"/>).</summary>
    ValueTask ReleaseReservationAsync(BudgetReservation reservation, CancellationToken cancellationToken = default)
        => ReleaseReservationAsync(reservation, BudgetReleaseMode.Committed, cancellationToken);

    /// <summary>
    /// Holds <paramref name="projectedCost"/> against every active currency budget in <paramref name="currency"/> that
    /// applies to the caller, before the provider call is made. Throws <see cref="LariException"/> (BudgetExceeded) when
    /// committed spend plus outstanding holds plus the projection would exceed a budget. The caller records the usage
    /// and then releases the reservation, whether the call succeeded or failed.
    /// </summary>
    ValueTask<GenerationBudgetReservation> ReserveGenerationCostAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal projectedCost,
        string currency,
        CancellationToken cancellationToken = default);

    /// <summary>Releases a reservation returned by <see cref="ReserveGenerationCostAsync"/> or <see cref="ReserveUsdUpToAsync"/>. Releasing twice is harmless.</summary>
    ValueTask ReleaseGenerationReservationAsync(
        GenerationBudgetReservation reservation,
        BudgetReleaseMode mode,
        CancellationToken cancellationToken = default);

    /// <summary>Releases a generation reservation whose usage is recorded (<see cref="BudgetReleaseMode.Committed"/>).</summary>
    ValueTask ReleaseGenerationReservationAsync(
        GenerationBudgetReservation reservation,
        CancellationToken cancellationToken = default)
        => ReleaseGenerationReservationAsync(reservation, BudgetReleaseMode.Committed, cancellationToken);

    /// <summary>Enforces the projected currency budget for one creative generation call.</summary>
    ValueTask ValidateGenerationUsageAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal projectedCost,
        CancellationToken cancellationToken = default);
}
