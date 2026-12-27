using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// R3.2: the memory config resolver
/// applies agent-bound <see cref="MemoryPolicy"/> templates and falls back to
/// module-derived tiers for unbound agents.
/// </summary>
public sealed class MemoryConfigResolverTests
{
    [Fact]
    public async Task ResolveAsync_WithoutBoundAgentAndNoModules_ReturnsFullTextOnly()
    {
        var resolver = Resolver(modules: []);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([MemoryTierKind.FullText], config.ActiveTiers);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, config.Strategy);
    }

    [Fact]
    public async Task ResolveAsync_WithVectorModuleEnabled_IncludesVectorTier()
    {
        var vectorModule = new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant");
        var resolver = Resolver(modules: [vectorModule]);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], config.ActiveTiers);
    }

    [Fact]
    public async Task ResolveAsync_WithTwoTiersAndNoSavedStrategy_MergesByPosition()
    {
        var vectorModule = new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant");
        var withStore = Resolver(rankingPolicyStore: new InMemoryMemoryRankingPolicyStore(), modules: [vectorModule]);
        var withoutStore = Resolver(modules: [vectorModule]);

        var fromStore = await withStore.ResolveAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        var fromModules = await withoutStore.ResolveAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(MemoryRankingStrategyKind.ReciprocalRankFusion, fromStore.Strategy);
        Assert.Equal(MemoryRankingStrategyKind.ReciprocalRankFusion, fromModules.Strategy);
    }

    [Fact]
    public async Task ResolveAsync_WithTwoTiers_AnExplicitScoreMergeIsRespected()
    {
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with
            {
                Strategy = MemoryRankingStrategyKind.ScoreMerge,
                UpdatedBy = "admin@example.test"
            },
            TestContext.Current.CancellationToken);
        var vectorModule = new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant");
        var resolver = Resolver(rankingPolicyStore: rankingStore, modules: [vectorModule]);

        var config = await resolver.ResolveAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, config.Strategy);
    }

    [Fact]
    public async Task ResolveAsync_WithOneTier_KeepsScoreMerge()
    {
        var resolver = Resolver(rankingPolicyStore: new InMemoryMemoryRankingPolicyStore(), modules: []);

        var config = await resolver.ResolveAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, config.Strategy);
    }

    [Fact]
    public async Task ResolveAsync_WithVectorModuleDisabled_ExcludesVectorTier()
    {
        var vectorModule = new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant");
        var resolver = Resolver(modules: [vectorModule], enableModules: false);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([MemoryTierKind.FullText], config.ActiveTiers);
    }

    [Fact]
    public async Task ResolveAsync_WithBoundAgentPolicy_UsesPolicyConfig()
    {
        var policy = MemoryPolicy.CreateDefault("tenant-a", "policy") with
        {
            Config = new MemoryConfig
            {
                ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector, MemoryTierKind.Graph],
                FinalTopK = 10,
                AutoInjectIntoContext = true
            }
        };
        var agent = Agent("tenant-a", memoryPolicyId: policy.Id);
        var resolver = Resolver(policy: policy, agent: agent, modules: []);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [MemoryTierKind.FullText, MemoryTierKind.Vector, MemoryTierKind.Graph],
            config.ActiveTiers);
        Assert.Equal(10, config.FinalTopK);
        Assert.True(config.AutoInjectIntoContext);
    }

    [Fact]
    public async Task ResolveAsync_WhenPolicyBelongsToAnotherTenant_IsNotApplied()
    {
        var policy = MemoryPolicy.CreateDefault("tenant-b", "policy") with
        {
            Config = new MemoryConfig { ActiveTiers = [MemoryTierKind.Vector] }
        };
        var agent = Agent("tenant-a", memoryPolicyId: policy.Id);
        var resolver = Resolver(policy: policy, agent: agent, modules: []);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.Equal([MemoryTierKind.FullText], config.ActiveTiers);
    }

    [Fact]
    public async Task ResolveAsync_WhenPolicyDoesNotExist_FallsBackToModuleDerived()
    {
        var agent = Agent("tenant-a", memoryPolicyId: Guid.NewGuid());
        var vectorModule = new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant");
        var resolver = Resolver(agent: agent, modules: [vectorModule]);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], config.ActiveTiers);
    }

    [Fact]
    public async Task ResolveAsync_AppliesRankingPolicyToModuleDerivedConfig()
    {
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with
            {
                FinalTopK = 2,
                AutoInjectIntoContext = true,
                AutoInjectTokenBudget = 400
            },
            TestContext.Current.CancellationToken);
        var vectorModule = new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant");
        var resolver = Resolver(
            rankingPolicyStore: rankingStore,
            modules: [vectorModule]);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], config.ActiveTiers);
        Assert.Equal(2, config.FinalTopK);
        Assert.True(config.AutoInjectIntoContext);
        Assert.Equal(400, config.AutoInjectTokenBudget);
    }

    [Fact]
    public async Task ResolveAsync_BoundMemoryPolicyWinsOverRankingPolicy()
    {
        var boundPolicy = MemoryPolicy.CreateDefault("tenant-a", "bound") with
        {
            Config = new MemoryConfig
            {
                FinalTopK = 9,
                AutoInjectIntoContext = false
            }
        };
        var agent = Agent("tenant-a", memoryPolicyId: boundPolicy.Id);
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with
            {
                FinalTopK = 1,
                AutoInjectIntoContext = true
            },
            TestContext.Current.CancellationToken);
        var resolver = Resolver(
            policy: boundPolicy,
            agent: agent,
            rankingPolicyStore: rankingStore,
            modules: []);

        var config = await resolver.ResolveAsync(
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.Equal(9, config.FinalTopK);
        Assert.False(config.AutoInjectIntoContext);
    }

    [Fact]
    public async Task ResolveAsync_AgentRankingPolicyOverridesTenantPolicyAndOtherAgentsInheritTenantPolicy()
    {
        var agent = Agent("tenant-a");
        var otherAgent = Agent("tenant-a");
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with
            {
                FinalTopK = 7,
                AutoInjectIntoContext = true
            },
            TestContext.Current.CancellationToken);
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with
            {
                AgentId = agent.Id,
                FinalTopK = 2,
                AutoInjectIntoContext = false
            },
            TestContext.Current.CancellationToken);

        var resolver = Resolver(
            agent: agent,
            rankingPolicyStore: rankingStore,
            modules: []);

        var scopedConfig = await resolver.ResolveAsync(
            "tenant-a", agent.Id, TestContext.Current.CancellationToken);
        var inheritedConfig = await resolver.ResolveAsync(
            "tenant-a", otherAgent.Id, TestContext.Current.CancellationToken);

        Assert.Equal(2, scopedConfig.FinalTopK);
        Assert.False(scopedConfig.AutoInjectIntoContext);
        Assert.Equal(7, inheritedConfig.FinalTopK);
        Assert.True(inheritedConfig.AutoInjectIntoContext);
    }

    private static DefaultMemoryConfigResolver Resolver(
        MemoryPolicy? policy = null,
        AgentDefinition? agent = null,
        bool enableModules = true,
        InMemoryMemoryRankingPolicyStore? rankingPolicyStore = null,
        params ModuleDescriptor[] modules)
    {
        var templates = new InMemoryMemoryPolicyTemplateStore();
        if (policy is not null)
        {
            templates.UpsertAsync(
                policy,
                TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
        }

        var agents = new InMemoryAgentRegistry();
        if (agent is not null)
        {
            agents.Register(agent);
        }

        var enablement = new InMemoryModuleEnablementStore();
        foreach (var module in modules)
        {
            enablement.UpsertAsync(
                new ModuleEnablementRecord(
                    "tenant-a",
                    module.Name,
                    enableModules,
                    DateTimeOffset.UtcNow,
                    "test"),
                TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
        }

        return new DefaultMemoryConfigResolver(
            templates,
            new InMemoryModuleRegistry(modules),
            enablement,
            agents,
            rankingPolicyStore);
    }

    private static AgentDefinition Agent(
        string tenantId,
        Guid? memoryPolicyId = null)
        => AgentDefinitions.CreateDefault(
            name: "test-agent",
            description: "test",
            memoryPolicyId: memoryPolicyId) with
        { TenantId = tenantId };
}
