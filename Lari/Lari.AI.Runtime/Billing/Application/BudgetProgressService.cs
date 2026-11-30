using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The admin budget progress report. The "next call" figures are computed from the definitions of the agents in the scope of each budget
/// (<see cref="IPreflightEstimator"/>), never from a value observed by a running call, so they are the same on every replica and after a
/// restart. An agent-scoped budget is judged against its agent; a user- or tenant-scoped budget against every enabled Lari agent visible to the
/// tenant (a user budget cannot know which agents its user may call). The held amounts are those of the shared hold store.
/// </summary>
public sealed class BudgetProgressService : IBudgetProgressService
{
    private readonly IBudgetService _budgetService;
    private readonly IPreflightEstimator? _estimator;
    private readonly IAgentRegistry? _agents;

    /// <summary>Creates the service; the estimator and the agent registry are optional.</summary>
    public BudgetProgressService(IBudgetService budgetService, IPreflightEstimator? estimator = null, IAgentRegistry? agents = null)
    {
        _budgetService = budgetService;
        _estimator = estimator;
        _agents = agents;
    }

    private sealed record AgentEstimate(AgentDefinition Agent, PreflightEstimate Estimate);

    /// <inheritdoc />
    public async Task<BudgetProgressReport> GetReportAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var statuses = await _budgetService.GetStatusesAsync(tenantId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var all = statuses.Count == 0 ? [] : await EstimateAllAsync(tenantId, cancellationToken);

        var items = new List<BudgetProgress>(statuses.Count);
        foreach (var status in statuses)
        {
            items.Add(BudgetProgress.FromStatus(status, now, await SummarizeAsync(status, all, cancellationToken)));
        }

        return new BudgetProgressReport(
            now,
            items
                .OrderBy(progress => progress.Scope)
                .ThenBy(progress => progress.LimitType)
                .ThenBy(progress => progress.UserId, StringComparer.Ordinal)
                .ThenBy(progress => progress.AgentId, StringComparer.Ordinal)
                .ToList());
    }

    private async Task<IReadOnlyList<AgentEstimate>> EstimateAllAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (_estimator is null || _agents is null)
        {
            return [];
        }

        var result = new List<AgentEstimate>();
        foreach (var agent in await _agents.ListAsync(tenantId, cancellationToken))
        {
            if (!agent.IsEnabled || !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await _estimator.EstimateAsync(agent, cancellationToken) is { } estimate)
            {
                result.Add(new AgentEstimate(agent, estimate));
            }
        }

        return result;
    }

    private async Task<AgentEstimateSummary> SummarizeAsync(
        BudgetStatus status, IReadOnlyList<AgentEstimate> all, CancellationToken cancellationToken)
    {
        var budget = status.Budget;
        var tokens = budget.LimitType == BudgetLimitType.Tokens;
        var heldTokens = tokens ? await _budgetService.GetHeldTokensAsync(budget, cancellationToken) : 0;
        var heldAmount = tokens ? 0m : await _budgetService.GetHeldAmountAsync(budget, cancellationToken);

        var inScope = budget.AgentId is null
            ? all
            : all.Where(item => string.Equals(item.Agent.Id.Value.ToString(), budget.AgentId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (inScope.Count == 0 || budget.IsUnlimited)
        {
            return AgentEstimateSummary.None with { HeldTokens = heldTokens, HeldAmount = heldAmount };
        }

        if (tokens)
        {
            var remaining = Math.Max(0m, status.Remaining - heldTokens);
            return new AgentEstimateSummary(
                inScope.Min(item => item.Estimate.Tokens),
                inScope.Max(item => item.Estimate.Tokens),
                inScope.Count,
                inScope.Count(item => item.Estimate.Tokens > remaining),
                null,
                heldTokens,
                heldAmount);
        }

        // A currency budget is judged by the agents whose model has a price in its currency; no price gives no estimate, never zero.
        var priced = inScope
            .Where(item => item.Estimate.Usd is not null
                && string.Equals(item.Estimate.Currency, budget.Currency, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (priced.Count == 0)
        {
            return AgentEstimateSummary.None with { HeldTokens = heldTokens, HeldAmount = heldAmount };
        }

        var remainingAmount = Math.Max(0m, status.Remaining - heldAmount);
        return new AgentEstimateSummary(
            null,
            null,
            priced.Count,
            priced.Count(item => item.Estimate.Usd > remainingAmount),
            priced.Min(item => item.Estimate.Usd),
            heldTokens,
            heldAmount);
    }
}
