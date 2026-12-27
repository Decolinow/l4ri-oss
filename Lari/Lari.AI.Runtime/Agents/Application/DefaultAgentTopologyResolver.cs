using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Computes the first-level delegation catalog. An agent is first-level when
/// it has no incoming explicit edge and is not a target discovered by an
/// available AllVisibleAgents parent.
/// Explicit edges are resolved before enablement and user access are applied,
/// so hiding a parent does not promote its children into the first-level
/// catalog. Dynamic AllVisibleAgents edges are added only for available parents
/// and targets. The built-in orchestrator itself is excluded from the graph.
/// </summary>
public sealed class DefaultAgentTopologyResolver(
    IAgentRegistry registry,
    IAgentAccessPolicy? accessPolicy = null,
    IAgentKnowledgeBaseResolver? knowledgeBases = null,
    AgentRoutingContextOptions? options = null) : IAgentTopologyResolver
{
    private readonly AgentRoutingContextOptions _options = options ?? new AgentRoutingContextOptions();

    /// <inheritdoc />
    public async ValueTask<AgentTopologySnapshot> ResolveAsync(
        string tenantId,
        string userId,
        AgentId? requestingAgentId = null,
        CancellationToken cancellationToken = default)
    {
        var tenantAgents = (await registry.ListAsync(tenantId, cancellationToken))
            .Where(agent => string.IsNullOrWhiteSpace(agent.TenantId)
                || agent.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            .Where(agent => agent.Kind != AgentKind.BuiltInDefaultOrchestrator)
            .ToArray();

        // Explicit DelegationTargets describe stable parent/child structure,
        // so preserve those edges even when the parent is disabled or the
        // current user cannot execute it.
        var tenantAgentIds = tenantAgents.Select(agent => agent.Id).ToHashSet();
        var delegatedIds = tenantAgents
            .SelectMany(agent => agent.DelegationTargets)
            .Where(tenantAgentIds.Contains)
            .ToHashSet();

        var available = tenantAgents
            .Where(agent => agent.IsEnabled
                && (requestingAgentId is null || agent.Id != requestingAgentId))
            .ToArray();

        if (accessPolicy is not null)
        {
            var permitted = new List<AgentDefinition>(available.Length);
            foreach (var agent in available)
            {
                if (await accessPolicy.CanRunAsync(agent, tenantId, userId, cancellationToken))
                {
                    permitted.Add(agent);
                }
            }

            available = permitted.ToArray();
        }

        // AllVisibleAgents is a dynamic discovery mode rather than an
        // ownership edge. Only a parent and targets available to this user
        // participate, so a denied or disabled legacy parent cannot hide every
        // otherwise-routable agent in the tenant.
        foreach (var parent in available.Where(agent =>
                     agent.AutoDelegateToAllAgents
                     || agent.DelegationMode == AgentDelegationMode.AllVisibleAgents))
        {
            foreach (var child in available.Where(candidate => candidate.Id != parent.Id))
            {
                delegatedIds.Add(child.Id);
            }
        }

        var allRoots = available
            .Where(agent => !delegatedIds.Contains(agent.Id))
            .OrderBy(agent => agent.OwnerModule ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(agent => agent.Id.Value)
            .ToArray();
        var roots = allRoots.Take(Math.Max(0, _options.MaxAgents)).ToArray();

        var summaries = new List<AgentRoutingSummary>(roots.Length);
        foreach (var agent in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var agentKnowledgeBases = knowledgeBases is null
                ? Array.Empty<KnowledgeBaseSummary>()
                : await knowledgeBases.ResolveSummariesAsync(agent, tenantId, cancellationToken);

            var allCapabilities = agent.Tools
                .Select(tool => tool.Name)
                .Concat(agent.Tags.Where(tag => !KnowledgeScope.IsScopeTag(tag)))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            summaries.Add(new AgentRoutingSummary(
                agent.Id,
                Trim(agent.Name, _options.MaxAgentDescriptionCharacters),
                Trim(agent.Description, _options.MaxAgentDescriptionCharacters),
                string.IsNullOrWhiteSpace(agent.OwnerModule) ? null : agent.OwnerModule,
                allCapabilities
                    .Take(Math.Max(0, _options.MaxCapabilitiesPerAgent))
                    .ToArray(),
                agentKnowledgeBases
                    .Take(Math.Max(0, _options.MaxKnowledgeBasesPerAgent))
                    .Select(summary => new KnowledgeBaseSummary(
                        Trim(summary.Name, _options.MaxKnowledgeBaseDescriptionCharacters),
                        Trim(summary.Description, _options.MaxKnowledgeBaseDescriptionCharacters)))
                    .ToArray())
            {
                TotalCapabilities = allCapabilities.Length,
                TotalKnowledgeBases = agentKnowledgeBases.Count
            });
        }

        var fingerprint = string.Join(
            "|",
            summaries.Select(summary =>
                $"{summary.Id.Value:N}:{summary.Name}:{string.Join(',', summary.KnowledgeBases.Select(kb => kb.Name))}"));
        var version = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)))
            .ToLowerInvariant()[..12];

        return new AgentTopologySnapshot(summaries, DateTimeOffset.UtcNow, version) { TotalFirstLevelAgents = allRoots.Length };
    }

    private static string Trim(string? value, int maxCharacters)
    {
        var normalized = string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (maxCharacters <= 0 || normalized.Length <= maxCharacters)
        {
            return normalized;
        }

        return normalized[..Math.Max(0, maxCharacters - 1)].TrimEnd() + "…";
    }
}
