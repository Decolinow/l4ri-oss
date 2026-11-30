namespace Lari.AI.Core.Billing.Domain;

/// <summary>What a hold counts: token budgets or the budgets of one currency.</summary>
public enum BudgetHoldUnit
{
    /// <summary>The hold counts tokens.</summary>
    Tokens = 0,
    /// <summary>The hold counts an amount of money in one currency.</summary>
    Currency = 1,
}

/// <summary>
/// A hold kept by an <c>IBudgetReservationStore</c> for a model call in flight, from before the call is made until its usage is on
/// the ledger. <see cref="Currency"/> is the upper-case currency code for <see cref="BudgetHoldUnit.Currency"/> and empty for tokens.
/// </summary>
public sealed record BudgetHold(
    Guid Id,
    string TenantId,
    string? UserId,
    string? AgentId,
    BudgetHoldUnit Unit,
    string Currency,
    decimal Amount,
    DateTimeOffset ExpiresAt);

/// <summary>
/// A budget a hold must fit under. <see cref="UserId"/> and <see cref="AgentId"/> are the scope of the budget (<c>null</c> means any): a hold
/// counts toward the budget when the budget is as wide as or wider than the hold. <see cref="Headroom"/> is the effective limit minus the
/// committed usage, read by the caller just before the call.
/// </summary>
public sealed record BudgetHoldConstraint(string? UserId, string? AgentId, decimal Headroom);

/// <summary>How much of the requested amount a hold takes.</summary>
public enum BudgetHoldMode
{
    /// <summary>All or nothing: the hold is stored with its full amount or refused.</summary>
    Exact = 0,

    /// <summary>The hold takes the smaller of the requested amount and the tightest remaining headroom, when that is at least the minimum.</summary>
    UpTo = 1,
}

/// <summary>
/// The outcome of a hold. <see cref="Granted"/> is the amount stored (the requested one for <see cref="BudgetHoldMode.Exact"/>);
/// <see cref="FailedConstraint"/> is the index of the first constraint the hold did not fit under; <see cref="HeldAtDecision"/> is the live
/// amount that counted toward that constraint at the moment of the decision.
/// </summary>
public sealed record BudgetHoldResult(bool Accepted, decimal Granted, int? FailedConstraint, decimal HeldAtDecision)
{
    /// <summary>
    /// When accepted with constraints: the smallest headroom left under any constraint after this hold (headroom minus the live holds that
    /// count toward it, this one included). The service reads the committed usage once more when it is small. Null with no constraint.
    /// </summary>
    public decimal? RoomAfter { get; init; }
}

/// <summary>What a caller does with a hold when the model call that took it has ended.</summary>
public enum BudgetReleaseMode
{
    /// <summary>The usage of the call is on the ledger: the hold is dropped.</summary>
    Committed = 0,

    /// <summary>The ledger row went to the outbox and cannot be read yet: the hold is kept (extended) until it lapses by itself.</summary>
    KeepUntilExpiry = 1,
}
