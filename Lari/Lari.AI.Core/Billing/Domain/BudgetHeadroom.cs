namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The room that is left before the active, limited budgets that apply to a caller are used up. <see cref="Tokens"/> is the
/// lowest remaining token budget (less tokens held by running calls where the service tracks them); <see cref="Usd"/> is the
/// lowest remaining USD currency budget. A value is <c>null</c> when no such budget applies.
/// </summary>
public readonly record struct BudgetHeadroom(long? Tokens, decimal? Usd)
{
    /// <summary>Computes the headroom from budget statuses, subtracting <paramref name="heldTokens"/> from each token budget.</summary>
    public static BudgetHeadroom From(
        IEnumerable<BudgetStatus> statuses,
        string? userId,
        string? agentId,
        Func<LariBudget, long>? heldTokens = null,
        Func<LariBudget, decimal>? heldUsd = null)
    {
        long? tokens = null;
        decimal? usd = null;
        foreach (var status in statuses)
        {
            var budget = status.Budget;
            if (!budget.IsActive || budget.IsUnlimited) continue;
            if (budget.UserId is not null && !budget.UserId.Equals(userId, StringComparison.Ordinal)) continue;
            if (budget.AgentId is not null && !budget.AgentId.Equals(agentId, StringComparison.Ordinal)) continue;
            if (budget.LimitType == BudgetLimitType.Tokens)
            {
                var left = (long)Math.Min(long.MaxValue, Math.Floor(status.Remaining)) - (heldTokens?.Invoke(budget) ?? 0);
                tokens = tokens is { } current ? Math.Min(current, left) : left;
            }
            else if (string.Equals(budget.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            {
                var left = status.Remaining - (heldUsd?.Invoke(budget) ?? 0m);
                usd = usd is { } current ? Math.Min(current, left) : left;
            }
        }

        return new BudgetHeadroom(tokens, usd);
    }
}
