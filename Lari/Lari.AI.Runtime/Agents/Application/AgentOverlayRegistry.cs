using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// The registry every consumer reads: the host's agents with each tenant's customizations merged in.
///
/// An agent the host defines (system-shared, empty <c>TenantId</c>) is returned to a tenant as the host definition plus that
/// tenant's <see cref="AgentOverride"/>, if any. Another tenant, and a caller without a tenant, see the host definition. The
/// merge happens at read time, so an edit or a reset takes effect on the next run without any cache to invalidate, and a run that
/// is already executing keeps the definition object it started with.
///
/// Writes pass through to the inner registry unchanged: a host agent is never rewritten per tenant (that would bake one tenant's
/// customization into the shared definition). Code that must read the host definition itself (the admin editor, to show the host
/// default) uses <see cref="GetHostAsync"/> and <see cref="ListHostAsync"/>.
/// </summary>
public sealed class AgentOverlayRegistry : IMutableAgentRegistry, IAgentVersionHistory
{
    private readonly IMutableAgentRegistry _inner;

    /// <summary>
    /// Creates the registry that overlays the tenant's overrides from <paramref name="overrides"/> on the agents of <paramref name="inner"/>.
    /// </summary>
    public AgentOverlayRegistry(IMutableAgentRegistry inner, IAgentOverrideStore overrides, AgentDraftStore? drafts = null)
    {
        Drafts = drafts;
        _inner = inner;
        Overrides = overrides;
    }

    /// <summary>The store of the tenants' customizations.</summary>
    public IAgentOverrideStore Overrides { get; }

    /// <summary>The drafts under test; null when this registry runs none.</summary>
    public AgentDraftStore? Drafts { get; }

    /// <inheritdoc />
    public async ValueTask<AgentDefinition?> GetAsync(
        AgentId agentId,
        string tenantId,
        AgentVersionId? versionId = null,
        CancellationToken cancellationToken = default)
    {
        if (AgentDraftVersions.PinOf(versionId) is { } draftId)
        {
            // Only while the agent itself is visible, and never the saved definition in its place.
            return Drafts?.Get(tenantId, draftId) is { } draft && draft.Id == agentId
                && await _inner.GetAsync(agentId, tenantId, null, cancellationToken) is not null
                    ? draft
                    : null;
        }

        var found = await _inner.GetAsync(agentId, tenantId, versionId, cancellationToken);
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return found;
        }

        if (versionId is null)
        {
            return found is not null && IsHostDefined(found)
                ? await MergeAsync(found, tenantId, cancellationToken)
                : found;
        }

        if (found is not null)
        {
            // A version that was stored: exactly the definition a run recorded (the host's, before any customization).
            return found;
        }

        // An unknown version of a host agent is the effective version a run recorded before a later edit or reset replaced it.
        // The run resumes on the current effective definition (documented), instead of failing.
        var latest = await _inner.GetAsync(agentId, tenantId, null, cancellationToken);
        return latest is not null && IsHostDefined(latest)
            ? await MergeAsync(latest, tenantId, cancellationToken)
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var agents = await _inner.ListAsync(tenantId, cancellationToken);
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return agents;
        }

        var overrides = (await Overrides.ListAsync(tenantId, cancellationToken)).ToDictionary(value => value.AgentId);
        if (overrides.Count == 0)
        {
            return agents;
        }

        return agents
            .Select(agent => IsHostDefined(agent) && overrides.TryGetValue(agent.Id.Value, out var value)
                ? AgentOverrideMerger.Apply(agent, value)
                : agent)
            .ToArray();
    }

    /// <inheritdoc />
    public ValueTask RegisterAsync(AgentDefinition agent, CancellationToken cancellationToken = default)
        => _inner.RegisterAsync(agent, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(
        AgentId agentId, string tenantId, CancellationToken cancellationToken = default)
        => _inner is IAgentVersionHistory history
            ? history.ListVersionsAsync(agentId, tenantId, cancellationToken)
            : ValueTask.FromResult<IReadOnlyList<AgentDefinition>>([]);

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(AgentId agentId, string tenantId, CancellationToken cancellationToken = default)
        => _inner.DeleteAsync(agentId, tenantId, cancellationToken);

    /// <summary>The host's definition of a shared agent, without any tenant customization; null for any other agent.</summary>
    public async ValueTask<AgentDefinition?> GetHostAsync(
        AgentId agentId, string tenantId, CancellationToken cancellationToken = default)
    {
        var found = await _inner.GetAsync(agentId, tenantId, null, cancellationToken);
        return found is not null && IsHostDefined(found) ? found : null;
    }

    /// <summary>Every agent visible to the tenant as stored: host agents unmerged.</summary>
    public ValueTask<IReadOnlyList<AgentDefinition>> ListHostAsync(
        string tenantId, CancellationToken cancellationToken = default)
        => _inner.ListAsync(tenantId, cancellationToken);

    /// <summary>True for an agent the host defines: system-shared, with no owning tenant.</summary>
    public static bool IsHostDefined(AgentDefinition agent) => string.IsNullOrWhiteSpace(agent.TenantId);

    private async ValueTask<AgentDefinition> MergeAsync(
        AgentDefinition host, string tenantId, CancellationToken cancellationToken)
    {
        var value = await Overrides.GetAsync(tenantId, host.Id.Value, cancellationToken);
        return value is null ? host : AgentOverrideMerger.Apply(host, value);
    }
}
