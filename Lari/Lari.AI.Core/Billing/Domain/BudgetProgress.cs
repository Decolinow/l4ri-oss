namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Scope of a budget within a tenant: a tenant-wide budget (applies to every
/// user and agent), a budget scoped to a single user, or a budget scoped to a single agent.
/// A budget that names both a user and an agent reports <see cref="User"/> (its agent id is still
/// carried in <see cref="BudgetProgress.AgentId"/>). New values are appended: the numeric values are stable.
/// </summary>
public enum BudgetScope
{
    /// <summary>The budget applies to the whole tenant.</summary>
    Tenant,
    /// <summary>The budget applies to one user.</summary>
    User,
    /// <summary>The budget applies to one agent.</summary>
    Agent,
}

/// <summary>
/// Live spend-vs-limit snapshot for a single active budget in its current
/// period. Spend is computed with the same semantics as budget enforcement
/// (chat sessions, the embedding usage ledger, and the generation image/video/voice
/// usage ledger, with currency budgets carrying cache-read pricing). Generation spend only counts toward currency-type
/// budgets; it has no token dimension.
/// </summary>
public sealed record BudgetProgress(
    Guid BudgetId,
    BudgetScope Scope,
    string? UserId,
    string? AgentId,
    BudgetLimitType LimitType,
    decimal Limit,
    decimal CurrentSpend,
    decimal Remaining,
    decimal UsagePercentage,
    BudgetPeriod Period,
    string PeriodLabel,
    bool IsBreached,
    bool IsApproaching,
    string Currency)
{
    /// <summary>
    /// Who or what the budget is scoped to: the user id for a <see cref="BudgetScope.User"/> budget, the agent id for an
    /// <see cref="BudgetScope.Agent"/> budget, null for a tenant budget. The admin screen resolves an agent id to its name.
    /// </summary>
    public string? ScopeTarget { get; init; }

    /// <summary>
    /// Token budgets only: the estimated size in tokens of the cheapest call that could still be made in this budget's scope, computed from
    /// the definitions of the agents in scope (system prompt, tool schemas, a configured typical history and user turn, and the output
    /// cap). It is an estimate, not a measurement; null when no agent in scope has one.
    /// </summary>
    public long? EstimatedNextCallTokens { get; init; }

    /// <summary>Token budgets only: the estimate of the largest agent in scope.</summary>
    public long? LargestAgentEstimateTokens { get; init; }

    /// <summary>Agents in the scope of this budget that have an estimate (enabled agents that run on Lari).</summary>
    public int AgentsInScope { get; init; }

    /// <summary>Agents in scope whose own estimate is larger than what this budget has left after the held amount.</summary>
    public int AgentsBlockedCount { get; init; }

    /// <summary>Currency budgets only: the estimated cost of the cheapest call that could still be made, when the model has a price in the budget's currency.</summary>
    public decimal? EstimatedNextCallUsd { get; init; }

    /// <summary>Token budgets only: tokens held by model calls in flight (on every replica that shares the hold store), which count against the budget.</summary>
    public long HeldTokens { get; init; }

    /// <summary>
    /// True when the next model call of this budget's scope would be refused before it is sent: the budget is used up, or even the smallest
    /// estimated call (<see cref="EstimatedNextCallTokens"/>, or <see cref="EstimatedNextCallUsd"/> for a currency budget) is larger than what
    /// remains after the held amount, so no agent in scope can run. A budget can be blocked while <see cref="IsBreached"/> is still false
    /// (for example at 80% used).
    /// </summary>
    public bool WouldBlockNextCall { get; init; }

    /// <summary>Plain-language reason when <see cref="WouldBlockNextCall"/> is true, otherwise null.</summary>
    public string? BlockingReason { get; init; }

    /// <summary>
    /// Maps an enforcement-level <see cref="BudgetStatus"/> into the admin
    /// progress shape, deriving the period label from the same window the
    /// spend was counted against.
    /// </summary>
    public static BudgetProgress FromStatus(
        BudgetStatus status,
        DateTimeOffset now,
        AgentEstimateSummary? estimates = null)
    {
        var budget = status.Budget;
        estimates ??= AgentEstimateSummary.None;
        var tokens = budget.LimitType == BudgetLimitType.Tokens;
        var scope = budget.UserId is not null
            ? BudgetScope.User
            : budget.AgentId is not null ? BudgetScope.Agent : BudgetScope.Tenant;
        var (wouldBlock, reason) = EvaluateBlocking(status, estimates);
        return new BudgetProgress(
            budget.Id,
            scope,
            budget.UserId,
            budget.AgentId,
            budget.LimitType,
            budget.EffectiveTotalLimit,
            status.CurrentUsage,
            status.Remaining,
            status.UsagePercentage,
            budget.Period,
            BudgetPeriodCalculator.GetPeriodLabel(budget.Period, now),
            status.IsExceeded,
            status.IsAlert,
            budget.Currency)
        {
            ScopeTarget = scope switch
            {
                BudgetScope.User => budget.UserId,
                BudgetScope.Agent => budget.AgentId,
                _ => null,
            },
            EstimatedNextCallTokens = tokens ? estimates.SmallestTokens : null,
            LargestAgentEstimateTokens = tokens ? estimates.LargestTokens : null,
            AgentsInScope = estimates.AgentsInScope,
            AgentsBlockedCount = estimates.AgentsBlocked,
            EstimatedNextCallUsd = tokens ? null : estimates.SmallestUsd,
            HeldTokens = tokens ? estimates.HeldTokens : 0,
            WouldBlockNextCall = wouldBlock,
            BlockingReason = reason,
        };
    }

    private static (bool WouldBlock, string? Reason) EvaluateBlocking(BudgetStatus status, AgentEstimateSummary estimates)
    {
        var budget = status.Budget;
        if (budget.IsUnlimited)
        {
            return (false, null);
        }

        var unit = budget.LimitType == BudgetLimitType.Tokens ? "tokens" : budget.Currency;
        if (status.IsExceeded)
        {
            return (true, $"Budget used up: {Format(status.CurrentUsage)} of {Format(budget.EffectiveTotalLimit)} {unit}. Every run in its scope is refused until the period ends or the limit is raised.");
        }

        if (budget.LimitType == BudgetLimitType.Tokens)
        {
            if (estimates.SmallestTokens is not { } tokens)
            {
                return (false, null);
            }

            var remaining = Math.Max(0m, status.Remaining - estimates.HeldTokens);
            return tokens > remaining
                ? (true, $"Next call blocked: even the smallest agent in scope needs an estimated {Whole(tokens)} tokens > remaining {Whole(remaining)} (used {Format(status.CurrentUsage)}, held {Whole(estimates.HeldTokens)}, limit {Format(budget.EffectiveTotalLimit)}). The pre-flight check refuses a call whose estimated size does not fit, so the budget can block while it is not yet breached.")
                : (false, null);
        }

        if (estimates.SmallestUsd is not { } usd)
        {
            return (false, null);
        }

        var remainingUsd = Math.Max(0m, status.Remaining - estimates.HeldAmount);
        return usd > remainingUsd
            ? (true, $"Next call blocked: even the smallest agent in scope needs an estimated {Format(usd)} {unit} > remaining {Format(remainingUsd)} (used {Format(status.CurrentUsage)}, held {Format(estimates.HeldAmount)}, limit {Format(budget.EffectiveTotalLimit)}).")
            : (false, null);

        static string Whole(decimal value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

        // Amounts below one unit keep their significant digits: a few thousandths of a dollar must not read as 0.
        static string Format(decimal value) => value.ToString(
            Math.Abs(value) < 1m ? "0.########" : "0.##", System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Admin report of live budget progress for a tenant. Only active budgets are
/// included; <see cref="Budgets"/> carries the tenant/user/agent scope on each row so
/// consumers can group by scope and agent.
/// </summary>
public sealed record BudgetProgressReport(
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<BudgetProgress> Budgets)
{
    /// <summary>The progress of the tenant-wide budgets.</summary>
    public IReadOnlyList<BudgetProgress> TenantBudgets =>
        Budgets.Where(progress => progress.Scope == BudgetScope.Tenant).ToList();

    /// <summary>The progress of the budgets scoped to a user.</summary>
    public IReadOnlyList<BudgetProgress> UserBudgets =>
        Budgets.Where(progress => progress.Scope == BudgetScope.User).ToList();

    /// <summary>The progress of the budgets scoped to an agent.</summary>
    public IReadOnlyList<BudgetProgress> AgentBudgets =>
        Budgets.Where(progress => progress.Scope == BudgetScope.Agent).ToList();
}
