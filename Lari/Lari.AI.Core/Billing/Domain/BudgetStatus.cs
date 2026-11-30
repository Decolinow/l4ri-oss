namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The state of a budget: its usage in the current period against its limit.
/// </summary>
/// <param name="Budget">The budget.</param>
/// <param name="CurrentUsage">Usage so far in the current period, in the budget's unit.</param>
/// <param name="IsExceeded">Whether usage has reached the limit.</param>
public sealed record BudgetStatus(
    LariBudget Budget,
    decimal CurrentUsage,
    bool IsExceeded)
{
    /// <summary>What is left under the limit, never below zero.</summary>
    public decimal Remaining => Math.Max(0, Budget.EffectiveTotalLimit - CurrentUsage);
    /// <summary>Usage as a fraction of the limit (1 is 100%); zero when the limit is not positive.</summary>
    public decimal UsagePercentage => Budget.EffectiveTotalLimit > 0 ? (CurrentUsage / Budget.EffectiveTotalLimit) : 0;

    /// <summary>
    /// True when the current usage crossed <c>Limit * AlertThreshold</c> but the
    /// budget is not yet exceeded. The runtime emits exactly one
    /// <c>BudgetAlert</c> run event per run when this is observed pre-run.
    /// </summary>
    public bool IsAlert =>
        !IsExceeded
        && Budget.AlertThreshold is > 0 and < 1
        && UsagePercentage >= Budget.AlertThreshold;
}
