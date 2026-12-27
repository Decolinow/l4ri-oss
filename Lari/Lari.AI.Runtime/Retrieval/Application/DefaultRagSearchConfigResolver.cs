using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Applies the resolution chain. The first non-null
/// binding wins: an agent-bound, resolvable <see cref="RagPolicy"/>; then a
/// collection-level <see cref="HybridSearchConfig"/>; then the tenant default
/// <see cref="RagPolicy"/>; then the module-derived default. A bound policy id that no longer resolves (deleted policy) and a
/// missing collection both fall through to the next tier instead of failing.
/// </summary>
public sealed class DefaultRagSearchConfigResolver : IRagSearchConfigResolver
{
    private readonly IModuleDerivedSearchConfigProvider _moduleDefaults;
    private readonly IRagCatalogStore _catalog;
    private readonly IRagPolicyStore _policies;
    private readonly IAgentRegistry? _agents;

    /// <summary>Creates the resolver over the module defaults, the catalog and the policies.</summary>
    public DefaultRagSearchConfigResolver(
        IModuleDerivedSearchConfigProvider moduleDefaults,
        IRagCatalogStore catalog,
        IRagPolicyStore policies,
        IAgentRegistry? agents = null)
    {
        _moduleDefaults = moduleDefaults;
        _catalog = catalog;
        _policies = policies;
        _agents = agents;
    }

    /// <inheritdoc />
    public async ValueTask<EffectiveRagSearchConfig> ResolveAsync(
        Guid collectionId,
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var collection = await _catalog.GetCollectionAsync(
            collectionId,
            tenantId,
            cancellationToken);

        if (agentId is not null
            && _agents is not null
            && await TryResolveAgentPolicyAsync(
                agentId,
                tenantId,
                cancellationToken) is { } policy)
        {
            return new EffectiveRagSearchConfig(
                policy.HybridSearch,
                policy.QueryLogEnabled,
                RagSearchConfigOrigin.Agent,
                policy.Name);
        }

        if (collection?.HybridConfig is { } hybrid)
        {
            return new EffectiveRagSearchConfig(
                hybrid,
                collection.QueryLogEnabled,
                RagSearchConfigOrigin.Collection);
        }

        // Two rules can carry the mark only after concurrent saves; the last one saved wins.
        var tenantDefault = (await _policies.ListAsync(tenantId, cancellationToken))
            .Where(policy => policy.IsTenantDefault)
            .OrderByDescending(policy => policy.UpdatedAt)
            .FirstOrDefault();
        if (tenantDefault is not null)
        {
            return new EffectiveRagSearchConfig(
                tenantDefault.HybridSearch,
                tenantDefault.QueryLogEnabled,
                RagSearchConfigOrigin.TenantDefault,
                tenantDefault.Name);
        }

        var moduleDefault = await _moduleDefaults.GetDefaultAsync(
            tenantId,
            cancellationToken);
        return new EffectiveRagSearchConfig(
            moduleDefault,
            collection?.QueryLogEnabled ?? true);
    }

    private async ValueTask<RagPolicy?> TryResolveAgentPolicyAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var agent = await _agents!.GetAsync(
            agentId,
            tenantId,
            cancellationToken: cancellationToken);
        if (agent?.RagPolicyId is not { } policyId)
        {
            return null;
        }

        return await _policies.GetAsync(
            policyId,
            tenantId,
            cancellationToken);
    }
}
