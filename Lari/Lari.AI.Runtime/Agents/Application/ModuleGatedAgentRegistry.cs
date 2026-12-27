using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>An agent registry decorator that takes the module enablement of the tenant into account.</summary>
public sealed class ModuleGatedAgentRegistry : IMutableAgentRegistry, IAgentVersionHistory
{
    private readonly IMutableAgentRegistry _inner;
    private readonly IModuleEnablementStore _enablementStore;

    /// <summary>Creates the registry over <paramref name="inner"/>.</summary>
    public ModuleGatedAgentRegistry(
        IMutableAgentRegistry inner,
        IModuleEnablementStore enablementStore)
    {
        _inner = inner;
        _enablementStore = enablementStore;
    }

    /// <inheritdoc />
    public async ValueTask RegisterAsync(
        AgentDefinition agent,
        CancellationToken cancellationToken = default)
    {
        var tenantId = agent.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            tenantId = "default";
        }

        var chatClientName = agent.ChatClientName?.Trim();
        if ((agent.Kind != AgentKind.BuiltInDefaultOrchestrator
                || !string.IsNullOrWhiteSpace(agent.TenantId))
            && !string.IsNullOrWhiteSpace(chatClientName))
        {
            // Provider factories and module descriptors are keyed by their
            // canonical lower-case module name (for example, "openrouter"),
            // while legacy agents and the admin UI may carry the display name
            // ("OpenRouter"). Mongo enablement lookups are case-sensitive,
            // so querying with the display name incorrectly reports an
            // enabled provider as disabled.
            var moduleName = chatClientName.ToLowerInvariant();
            var enablement = await _enablementStore.GetAsync(
                tenantId, moduleName, cancellationToken);
            if (!enablement.IsEnabled)
            {
                throw new ModuleNotEnabledException(
                    moduleName,
                    $"The module '{chatClientName}' is not enabled for tenant '{tenantId}'. Enable it before creating or updating agents that use it.");
            }
        }

        await _inner.RegisterAsync(agent, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<AgentDefinition?> GetAsync(
        AgentId agentId,
        string tenantId,
        AgentVersionId? versionId = null,
        CancellationToken cancellationToken = default)
        => _inner.GetAsync(agentId, tenantId, versionId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.ListAsync(tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(
        AgentId agentId, string tenantId, CancellationToken cancellationToken = default)
        => _inner is IAgentVersionHistory history
            ? history.ListVersionsAsync(agentId, tenantId, cancellationToken)
            : ValueTask.FromResult<IReadOnlyList<AgentDefinition>>([]);

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.DeleteAsync(agentId, tenantId, cancellationToken);
}
