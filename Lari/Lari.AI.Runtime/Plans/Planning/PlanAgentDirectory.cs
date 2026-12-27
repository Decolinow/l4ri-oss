using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>The agents an owner may use and the tools of the tenant, read once per planning.</summary>
internal sealed record PlanDirectory(IReadOnlyDictionary<Guid, AgentDefinition> Agents, IReadOnlyDictionary<string, ToolDescriptor> Tools)
{
    public static async Task<PlanDirectory> LoadAsync(
        IAgentRegistry registry, IAgentAccessPolicy access, IToolRegistry? tools, string tenantId, string userId,
        CancellationToken cancellationToken)
    {
        var agents = new Dictionary<Guid, AgentDefinition>();
        foreach (var agent in await registry.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            if (await access.CanRunAsync(agent, tenantId, userId, cancellationToken).ConfigureAwait(false)) agents[agent.Id.Value] = agent;
        }

        var byName = new Dictionary<string, ToolDescriptor>(StringComparer.OrdinalIgnoreCase);
        if (tools is not null)
        {
            foreach (var tool in await tools.ListAsync(ToolQuery.All, tenantId, cancellationToken).ConfigureAwait(false))
            {
                byName[tool.Name] = tool;
            }
        }

        return new PlanDirectory(agents, byName);
    }

    /// <summary>The highest risk of what the agent can do; an agent that is not there counts as writing.</summary>
    public ToolRisk RiskOf(Guid agentId)
        => Agents.TryGetValue(agentId, out var agent) ? RiskOf(agent, name => Tools.GetValueOrDefault(name)) : ToolRisk.Write;

    /// <summary>
    /// The one rule of the planner and of the plan tools: it decides whether a person approves the plan, so it errs toward the higher
    /// risk. What skills, delegation, code execution and external backends reach is not listed, so it counts as writing.
    /// </summary>
    public static ToolRisk RiskOf(AgentDefinition agent, Func<string, ToolDescriptor?> live)
    {
        var risk = agent.Risk;
        foreach (var tool in agent.Tools.Where(t => !PlanToolNames.Contains(t.Name) && !OwnMemoryToolNames.Contains(t.Name)))
        {
            var found = live(tool.Name)?.Risk ?? tool.Risk;
            if (found > risk) risk = found;
        }

        var reachesMore = agent.SkillBindings.Any(b => b.IsEnabled) || agent.AllowSelfDelegation || agent.DelegationTargets.Count > 0
            || agent.SubAgents.Count > 0 || agent.AutoDelegateToAllAgents || agent.DelegationMode != AgentDelegationMode.Explicit
            || agent.AllowCodeExecution
            || !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase);
        return reachesMore && risk == ToolRisk.ReadOnly ? ToolRisk.Write : risk;
    }

    // The plan tools change the plan only, never anything outside it.
    public static readonly IReadOnlySet<string> PlanToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "plan_start", "plan_list_agents", "plan_create", "plan_update", "plan_read", "task_report", "task_note" };

    // They write only the caller's own memories, so they do not make a plan wait for a person. Forgetting (delete_memory) still does.
    public static readonly IReadOnlySet<string> OwnMemoryToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "save_memory", "update_memory" };

    public bool Writes(PlanAssignee assignee, Guid? requestingAgentId)
        => (assignee.Kind switch
        {
            PlanAssigneeKind.Self => requestingAgentId,
            PlanAssigneeKind.Agent => assignee.AgentId,
            _ => null
        }) is { } id && RiskOf(id) != ToolRisk.ReadOnly;

    public PlanValidationContext ValidationContext() => new()
    {
        CanUseAgent = Agents.ContainsKey,
        IsModelAllowed = (id, model) => Agents.TryGetValue(id, out var agent)
            && (string.Equals(agent.ModelId, model, StringComparison.Ordinal)
                || agent.FallbackModels.Any(f => f.ModelId == model) || agent.SelfDelegationModels.Contains(model)),
        RiskOfTool = name => Tools.GetValueOrDefault(name)?.Risk
    };

    public string Describe()
    {
        var agents = string.Join('\n', Agents.Values.OrderBy(a => a.Name, StringComparer.Ordinal).Select(a =>
            $"- id {a.Id.Value}: {a.Name}. {Cut(a.Description, 300)} Highest tool risk: {RiskOf(a.Id.Value)}."
            + $" Models: {string.Join(", ", new[] { a.ModelId }.Concat(a.SelfDelegationModels).Where(m => m.Length > 0).Distinct())}"));
        var checks = string.Join('\n', Tools.Values.Where(t => t.Risk == ToolRisk.ReadOnly && !t.EffectiveRequiresApproval)
            .OrderBy(t => t.Name, StringComparer.Ordinal).Take(60)
            .Select(t => $"- {t.Name}({string.Join(", ", t.Parameters.Select(p => p.Name))}): {Cut(t.Description, 150)}"));
        return $"Agents:\n{agents}\n\nRead-only tools for tool_check:\n{(checks.Length == 0 ? "(none)" : checks)}";
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}
