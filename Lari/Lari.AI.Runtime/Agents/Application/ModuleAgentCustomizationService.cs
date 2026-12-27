using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Resolves the library-owned defaults for tenant-scoped module agents and
/// applies an explicit reset without replacing the agent identity. Module
/// activation remains non-destructive; this service is only used when an
/// administrator explicitly asks to restore a default.
/// </summary>
public sealed class ModuleAgentCustomizationService(
    IEnumerable<IModuleActivationHandler> activationHandlers)
{
    private readonly IReadOnlyList<IModuleActivationHandler> _activationHandlers =
        activationHandlers.ToArray();

    /// <summary>Returns the default agents that the module activation handlers declare for the tenant.</summary>
    public IReadOnlyList<AgentDefinition> GetDefaults(string tenantId)
        => _activationHandlers
            .SelectMany(handler => handler.GetDefaultAgents(tenantId))
            .ToArray();

    /// <summary>The same as <see cref="GetDefaults"/>, for handlers whose defaults need a lookup.</summary>
    public async ValueTask<IReadOnlyList<AgentDefinition>> GetDefaultsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var defaults = new List<AgentDefinition>();
        foreach (var handler in _activationHandlers)
        {
            defaults.AddRange(await handler.GetDefaultAgentsAsync(tenantId, cancellationToken));
        }

        return defaults;
    }

    /// <summary>Returns the default the agent derives from (same owner module and name), or <c>null</c>.</summary>
    public AgentDefinition? FindDefault(
        AgentDefinition agent,
        IReadOnlyList<AgentDefinition> defaults)
    {
        if (agent.Kind != AgentKind.Module || string.IsNullOrWhiteSpace(agent.OwnerModule))
        {
            return null;
        }

        return defaults.FirstOrDefault(candidate =>
            candidate.Kind == AgentKind.Module
            && candidate.OwnerModule is not null
            && candidate.OwnerModule.Equals(agent.OwnerModule, StringComparison.OrdinalIgnoreCase)
            && candidate.Name.Equals(agent.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Applies the default over the current agent, keeping the changes a tenant made.</summary>
    public AgentDefinition ApplyDefault(
        AgentDefinition current,
        AgentDefinition defaultAgent,
        IReadOnlyList<AgentDefinition> defaults,
        IReadOnlyList<AgentDefinition> tenantAgents)
    {
        var defaultById = defaults.ToDictionary(agent => agent.Id.Value);
        var tenantByName = tenantAgents
            .Where(agent => !string.IsNullOrWhiteSpace(agent.Name))
            .GroupBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var tenantById = tenantAgents.ToDictionary(agent => agent.Id.Value);

        // Seed definitions create fresh IDs on every call. Resolve delegation
        // edges by the stable agent name so a reset keeps the tenant's current
        // agent identities and version history intact.
        var defaultTargets = defaultAgent.DelegationTargets
            .Select(targetId => defaultById.TryGetValue(targetId.Value, out var defaultTarget)
                && tenantByName.TryGetValue(defaultTarget.Name, out var tenantTarget)
                    ? tenantTarget.Id
                    : null)
            .Where(target => target is not null)
            .Select(target => target!)
            .ToList();

        // Other enabled modules may have contributed a specialist target to
        // this agent. Keep those edges while restoring the owning module's
        // own delegation graph; the contribution can be disabled independently.
        foreach (var targetId in current.DelegationTargets)
        {
            if (!tenantById.TryGetValue(targetId.Value, out var target)
                || target.OwnerModule is null
                || target.OwnerModule.Equals(current.OwnerModule, StringComparison.OrdinalIgnoreCase)
                || defaultTargets.Contains(target.Id))
            {
                continue;
            }

            defaultTargets.Add(target.Id);
        }

        var defaultTools = defaultAgent.Tools.ToList();
        foreach (var tool in current.Tools)
        {
            if (string.IsNullOrWhiteSpace(tool.OwnerModule)
                || tool.OwnerModule.Equals(current.OwnerModule, StringComparison.OrdinalIgnoreCase)
                || defaultTools.Any(candidate => candidate.Name.Equals(tool.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            defaultTools.Add(tool);
        }

        var tags = defaultAgent.Tags
            .Concat(current.Tags.Where(tag => tag.StartsWith("lari:", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return defaultAgent with
        {
            Id = current.Id,
            VersionId = AgentVersionId.Create(),
            TenantId = current.TenantId,
            IsEnabled = current.IsEnabled,
            DelegationTargets = defaultTargets,
            Tools = defaultTools,
            Tags = tags,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    /// <summary>Whether the agent differs from the default in more than the fields the module owns.</summary>
    public bool IsCustomized(AgentDefinition current, AgentDefinition effectiveDefault)
    {
        var comparableCurrent = current with
        {
            Id = effectiveDefault.Id,
            VersionId = effectiveDefault.VersionId,
            TenantId = effectiveDefault.TenantId,
            IsEnabled = effectiveDefault.IsEnabled,
            CreatedAt = effectiveDefault.CreatedAt,
            OriginalCreatedAt = effectiveDefault.OriginalCreatedAt
        };

        return JsonSerializer.Serialize(comparableCurrent)
            != JsonSerializer.Serialize(effectiveDefault);
    }
}
