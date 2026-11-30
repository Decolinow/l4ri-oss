using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// The shared store of the budget holds of calls in flight. The budget check and the hold are one atomic operation of the store, so two
/// replicas cannot together pass a limit by what the other one holds. A durable adapter (MongoDB, PostgreSQL) is the source of truth;
/// the in-memory adapter keeps the holds of one process.
/// </summary>
public interface IBudgetReservationStore
{
    /// <summary>
    /// Atomically: drops the expired holds of the tenant, then checks for every constraint that the live holds matching it plus the amount
    /// fit under its headroom, and only when all pass stores the hold. <see cref="BudgetHoldMode.Exact"/> is all or nothing;
    /// <see cref="BudgetHoldMode.UpTo"/> stores the smaller of the amount and the tightest remaining headroom when that is at least
    /// <paramref name="minimum"/>, otherwise refuses. With no constraint the hold is stored as requested.
    /// </summary>
    ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default);

    /// <summary>Drops a hold. An unknown id is harmless.</summary>
    ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default);

    /// <summary>Moves the expiry of a live hold (never earlier). An unknown id is harmless.</summary>
    ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// The live amount that counts toward a budget of the given scope (<paramref name="userId"/> and <paramref name="agentId"/> null mean
    /// any): the holds of the tenant in the unit (and currency) that are not expired at <paramref name="now"/>.
    /// </summary>
    ValueTask<decimal> SumLiveAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>The holds of the tenant that are not expired at <paramref name="now"/>.</summary>
    ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default);
}
