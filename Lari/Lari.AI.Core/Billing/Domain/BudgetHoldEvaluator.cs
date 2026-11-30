namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The rule every hold store applies, in one place: which live holds count toward a budget, and whether a new hold fits. A store that
/// decides in memory (the in-memory store, the MongoDB document) calls <see cref="Evaluate"/>; the PostgreSQL store and the Redis script
/// implement the same rule in their own language and are checked against it by the shared contract suite.
/// </summary>
public static class BudgetHoldEvaluator
{
    /// <summary>
    /// True when a hold of <paramref name="holdUserId"/> and <paramref name="holdAgentId"/> counts toward a budget of the given scope
    /// (<c>null</c> means any): the budget is as wide as or wider than the hold.
    /// </summary>
    public static bool Counts(string? budgetUserId, string? budgetAgentId, string? holdUserId, string? holdAgentId)
        => (budgetUserId is null || string.Equals(budgetUserId, holdUserId, StringComparison.Ordinal))
            && (budgetAgentId is null || string.Equals(budgetAgentId, holdAgentId, StringComparison.Ordinal));

    /// <summary>The upper-case form of a currency code, which is how a currency hold is stored and compared.</summary>
    public static string NormalizeCurrency(BudgetHoldUnit unit, string? currency)
        => unit == BudgetHoldUnit.Tokens ? string.Empty : (currency ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>The live holds of the same unit and currency as <paramref name="hold"/> (already free of expired ones).</summary>
    public static decimal HeldFor(IEnumerable<BudgetHold> live, BudgetHold hold, BudgetHoldConstraint constraint)
    {
        var currency = NormalizeCurrency(hold.Unit, hold.Currency);
        var total = 0m;
        foreach (var other in live)
        {
            if (other.Unit == hold.Unit
                && string.Equals(NormalizeCurrency(other.Unit, other.Currency), currency, StringComparison.Ordinal)
                && Counts(constraint.UserId, constraint.AgentId, other.UserId, other.AgentId))
            {
                total += other.Amount;
            }
        }

        return total;
    }

    /// <summary>
    /// Decides a hold against the live holds of the tenant. Returns the amount to store (the request for
    /// <see cref="BudgetHoldMode.Exact"/>, the grant for <see cref="BudgetHoldMode.UpTo"/>) or the first constraint that refused it.
    /// </summary>
    public static BudgetHoldResult Evaluate(
        IReadOnlyCollection<BudgetHold> live,
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum)
    {
        var helds = new decimal[constraints.Count];
        for (var index = 0; index < constraints.Count; index++)
        {
            helds[index] = HeldFor(live, hold, constraints[index]);
        }

        return Decide(hold.Amount, helds, constraints, mode, minimum);
    }

    /// <summary>
    /// The decision itself, from the live amount already counted toward each constraint (<paramref name="helds"/>, one per constraint). A store
    /// that sums in its own query (PostgreSQL) calls this with its sums.
    /// </summary>
    public static BudgetHoldResult Decide(
        decimal amount,
        IReadOnlyList<decimal> helds,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum)
    {
        var tightest = decimal.MaxValue;
        int? tightestIndex = null;
        var tightestHeld = 0m;
        for (var index = 0; index < constraints.Count; index++)
        {
            var held = helds[index];
            var room = constraints[index].Headroom - held;
            if (mode == BudgetHoldMode.Exact && amount > room)
            {
                return new BudgetHoldResult(false, 0m, index, held);
            }

            if (room < tightest)
            {
                tightest = room;
                tightestIndex = index;
                tightestHeld = held;
            }
        }

        var granted = amount;
        if (mode == BudgetHoldMode.UpTo && tightestIndex is not null)
        {
            granted = Math.Min(amount, tightest);
            if (granted < 0m || granted < minimum)
            {
                return new BudgetHoldResult(false, 0m, tightestIndex, tightestHeld);
            }
        }

        return new BudgetHoldResult(true, granted, null, 0m)
        {
            RoomAfter = tightestIndex is null ? null : tightest - granted
        };
    }
}
