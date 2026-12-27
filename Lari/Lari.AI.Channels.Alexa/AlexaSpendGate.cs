using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Channels.Alexa;

internal interface IAlexaSpendGate
{
    /// <summary>Whether the agent may be called: it has a money limit of its own and the limit is not reached.</summary>
    ValueTask<bool> AllowsAsync(string tenantId, string agentId, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the limit from the budgets of the voice agent. What the agents it can delegate to spent counts against the same limit.
/// No budget, or no budget service, means the agent is not called.
/// </summary>
internal sealed class BudgetAlexaSpendGate(
    IBudgetStore? budgets = null, IBudgetService? usage = null, IAgentRegistry? agents = null) : IAlexaSpendGate
{
    public async ValueTask<bool> AllowsAsync(string tenantId, string agentId, CancellationToken cancellationToken)
    {
        if (budgets is null || usage is null)
        {
            return false;
        }

        var limits = (await budgets.ListAsync(tenantId, cancellationToken))
            .Where(budget => budget is { IsActive: true, IsUnlimited: false, LimitType: BudgetLimitType.Currency, UserId: null }
                && budget.AgentId == agentId)
            .Select(budget => budget.Id)
            .ToHashSet();
        if (limits.Count == 0)
        {
            return false;
        }

        var delegates = await DelegatesAsync(tenantId, agentId, cancellationToken);
        foreach (var status in (await usage.GetStatusesAsync(tenantId, cancellationToken))
            .Where(status => limits.Contains(status.Budget.Id)))
        {
            if (status.IsExceeded)
            {
                return false;
            }

            var spent = status.CurrentUsage;
            foreach (var other in delegates)
            {
                if (await usage.GetUsageAsync(status.Budget with { AgentId = other }, cancellationToken) is not { } used)
                {
                    return false;
                }

                spent += used;
            }

            if (delegates.Count > 0 && status.Budget.IsLimitExceeded(spent))
            {
                return false;
            }
        }

        return true;
    }

    // Every agent a run of this one could reach. An agent that discovers its targets may reach any of them.
    private async ValueTask<HashSet<string>> DelegatesAsync(string tenantId, string agentId, CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (agents is null || !Guid.TryParse(agentId, out var root))
        {
            return found;
        }

        var waiting = new Queue<AgentId>([new AgentId(root)]);
        while (waiting.TryDequeue(out var next))
        {
            if (await agents.GetAsync(next, tenantId, null, cancellationToken) is not { } agent)
            {
                continue;
            }

            var targets = agent.DelegationMode == AgentDelegationMode.Explicit && !agent.AutoDelegateToAllAgents
                ? agent.DelegationTargets
                : (await agents.ListAsync(tenantId, cancellationToken)).Select(target => target.Id).ToArray();
            foreach (var target in targets)
            {
                if (target.Value != root && found.Add(target.Value.ToString()))
                {
                    waiting.Enqueue(target);
                }
            }
        }

        return found;
    }
}
