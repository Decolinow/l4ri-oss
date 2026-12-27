using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Applies the memory resolution chain: an agent-bound,
/// resolvable <see cref="MemoryPolicy"/> template wins; otherwise tiers are
/// derived from the enabled modules (full-text always on, vector when a
/// VectorStorage module is enabled, graph when a GraphStorage module is
/// enabled) and the tenant/agent ranking policy is applied to those tiers.
/// A bound policy id that no longer resolves (deleted policy) and a policy
/// belonging to another tenant fall through to the module-derived config
/// instead of failing.
/// </summary>
public sealed class DefaultMemoryConfigResolver : IMemoryConfigResolver
{
    private readonly IMemoryPolicyTemplateStore _policyTemplates;
    private readonly IModuleRegistry? _moduleRegistry;
    private readonly IModuleEnablementStore? _moduleEnablementStore;
    private readonly IAgentRegistry? _agents;
    private readonly IMemoryRankingPolicyStore? _rankingPolicyStore;

    /// <summary>Creates the resolver over the policy templates; the other dependencies are optional.</summary>
    public DefaultMemoryConfigResolver(
        IMemoryPolicyTemplateStore policyTemplates,
        IModuleRegistry? moduleRegistry = null,
        IModuleEnablementStore? moduleEnablementStore = null,
        IAgentRegistry? agents = null,
        IMemoryRankingPolicyStore? rankingPolicyStore = null)
    {
        _policyTemplates = policyTemplates;
        _moduleRegistry = moduleRegistry;
        _moduleEnablementStore = moduleEnablementStore;
        _agents = agents;
        _rankingPolicyStore = rankingPolicyStore;
    }

    /// <inheritdoc />
    public async ValueTask<MemoryConfig> ResolveAsync(
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        if (agentId is not null
            && _agents is not null
            && await TryResolveAgentPolicyAsync(
                agentId,
                tenantId,
                cancellationToken) is { } policy)
        {
            return policy.Config;
        }

        var moduleConfig = await DeriveModuleConfigAsync(tenantId, cancellationToken);
        if (_rankingPolicyStore is null)
        {
            return moduleConfig;
        }

        // The older ranking-policy surface is still exposed by the admin API.
        // Apply it only after the newer agent-bound MemoryPolicy has had the
        // opportunity to win, while preserving the module-derived active tiers.
        var rankingPolicy = await _rankingPolicyStore.GetAsync(
            tenantId,
            agentId,
            cancellationToken);
        // A policy nobody saved comes back as the stored default: it must not undo the strategy derived from the tiers.
        var applied = moduleConfig.WithRanking(rankingPolicy);
        return IsUnsetDefault(rankingPolicy) ? applied with { Strategy = moduleConfig.Strategy } : applied;
    }

    private static bool IsUnsetDefault(MemoryRankingPolicy policy)
        => policy.Strategy == MemoryRankingStrategyKind.ScoreMerge
            && string.Equals(policy.UpdatedBy, "system", StringComparison.Ordinal);

    private async ValueTask<MemoryPolicy?> TryResolveAgentPolicyAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var agent = await _agents!.GetAsync(
            agentId,
            tenantId,
            cancellationToken: cancellationToken);
        if (agent?.MemoryPolicyId is not { } policyId)
        {
            return null;
        }

        return await _policyTemplates.GetAsync(
            policyId,
            tenantId,
            cancellationToken);
    }

    private async ValueTask<MemoryConfig> DeriveModuleConfigAsync(
        string tenantId,
        CancellationToken cancellationToken)
    {
        var config = MemoryConfig.CreateDefault();
        if (_moduleRegistry is null || _moduleEnablementStore is null)
        {
            // No module enforcement wired: full-text only, matching the
            // always-on core tier.
            return config;
        }

        var tiers = new List<MemoryTierKind>
        {
            MemoryTierKind.FullText
        };
        foreach (var module in _moduleRegistry.ListRegistered())
        {
            if (!TryGetTier(module.Category, out var tier)
                || tiers.Contains(tier))
            {
                continue;
            }

            var record = await _moduleEnablementStore.GetAsync(
                tenantId,
                module.Name,
                cancellationToken);
            if (record.IsEnabled)
            {
                tiers.Add(tier);
            }
        }

        // Raw scores of a text tier and a vector tier are not on one scale (the text tier gives 1.0 to any match), so with
        // more than one tier the default merges by position. A policy somebody saved still wins.
        return config with
        {
            ActiveTiers = tiers,
            Strategy = tiers.Count > 1 ? MemoryRankingStrategyKind.ReciprocalRankFusion : config.Strategy
        };
    }

    private static bool TryGetTier(
        ModuleCategory category,
        out MemoryTierKind tier)
    {
        switch (category)
        {
            case ModuleCategory.VectorStorage:
                tier = MemoryTierKind.Vector;
                return true;
            case ModuleCategory.GraphStorage:
                tier = MemoryTierKind.Graph;
                return true;
            default:
                tier = default;
                return false;
        }
    }
}
