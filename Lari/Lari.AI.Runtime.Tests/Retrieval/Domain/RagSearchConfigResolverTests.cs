using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class RagSearchConfigResolverTests
{
    private static RagCollectionRecord Collection(
        string tenantId,
        HybridSearchConfig? hybridConfig = null,
        bool queryLogEnabled = true)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = "test-coll",
            Description = "test",
            VectorStoreName = "qdrant",
            EmbeddingDimensions = 1536,
            IsEnabled = true,
            HybridConfig = hybridConfig,
            QueryLogEnabled = queryLogEnabled,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    private static RagPolicy Policy(
        string tenantId,
        HybridSearchConfig hybridSearch,
        bool queryLogEnabled = true)
        => RagPolicy.CreateDefault(tenantId, "test-policy") with
        {
            HybridSearch = hybridSearch,
            QueryLogEnabled = queryLogEnabled
        };

    private static AgentDefinition Agent(
        string tenantId,
        Guid? ragPolicyId = null)
        => AgentDefinitions.CreateDefault(
            name: "test-agent",
            description: "test",
            ragPolicyId: ragPolicyId) with
        { TenantId = tenantId };

    private static DefaultRagSearchConfigResolver Resolver(
        RagCollectionRecord? collection = null,
        RagPolicy? policy = null,
        AgentDefinition? agent = null,
        params ModuleDescriptor[] modules)
    {
        var catalog = new InMemoryRagCatalogStore();
        if (collection is not null)
        {
            catalog.UpsertCollectionAsync(
                collection,
                TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
        }

        var policies = new InMemoryRagPolicyStore();
        if (policy is not null)
        {
            policies.UpsertAsync(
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
                    collection?.TenantId ?? "tenant-a",
                    module.Name,
                    true,
                    DateTimeOffset.UtcNow,
                    "test"),
                TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
        }

        var moduleDefaults = new ModuleDerivedSearchConfigProvider(
            new InMemoryModuleRegistry(modules),
            enablement);

        return new DefaultRagSearchConfigResolver(
            moduleDefaults,
            catalog,
            policies,
            agents);
    }

    [Fact]
    public async Task ResolveAsync_WhenAgentPolicyBound_OverridesCollectionAndModuleDefaults()
    {
        var policy = Policy(
            "tenant-a",
            new HybridSearchConfig
            {
                VectorEnabled = false,
                KeywordEnabled = true,
                GraphEnabled = true,
                MaxResults = 3
            },
            queryLogEnabled: false);
        var collection = Collection(
            "tenant-a",
            new HybridSearchConfig { VectorEnabled = true },
            queryLogEnabled: true);
        var agent = Agent("tenant-a", ragPolicyId: policy.Id);
        var resolver = Resolver(
            collection: collection,
            policy: policy,
            agent: agent,
            modules: new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"));

        var effective = await resolver.ResolveAsync(
            collection.Id,
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.False(effective.HybridSearch.VectorEnabled);
        Assert.True(effective.HybridSearch.GraphEnabled);
        Assert.Equal(3, effective.HybridSearch.MaxResults);
        Assert.False(effective.QueryLogEnabled);
    }

    [Fact]
    public async Task ResolveAsync_WhenAgentUnboundAndCollectionConfigPresent_UsesCollectionConfig()
    {
        var collection = Collection(
            "tenant-a",
            new HybridSearchConfig
            {
                VectorEnabled = false,
                KeywordEnabled = true,
                GraphEnabled = false,
                MaxResults = 8
            },
            queryLogEnabled: false);
        var agent = Agent("tenant-a");
        var resolver = Resolver(
            collection: collection,
            agent: agent,
            modules: new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"));

        var effective = await resolver.ResolveAsync(
            collection.Id,
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.False(effective.HybridSearch.VectorEnabled);
        Assert.True(effective.HybridSearch.KeywordEnabled);
        Assert.Equal(8, effective.HybridSearch.MaxResults);
        Assert.False(effective.QueryLogEnabled);
    }

    [Fact]
    public async Task ResolveAsync_WhenNoCollectionConfig_UsesModuleDerivedDefault()
    {
        var collection = Collection("tenant-a");
        var resolver = Resolver(
            collection: collection,
            modules: new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"));

        var effective = await resolver.ResolveAsync(
            collection.Id,
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(effective.HybridSearch.VectorEnabled);
        Assert.True(effective.HybridSearch.KeywordEnabled);
        Assert.False(effective.HybridSearch.GraphEnabled);
        Assert.True(effective.QueryLogEnabled);
    }

    [Fact]
    public async Task ResolveAsync_WhenAgentPolicyIdDoesNotResolve_FallsBackToCollectionConfig()
    {
        var policy = Policy(
            "tenant-a",
            new HybridSearchConfig { VectorEnabled = false, MaxResults = 1 });
        var collection = Collection(
            "tenant-a",
            new HybridSearchConfig { VectorEnabled = true, MaxResults = 6 });
        var agent = Agent("tenant-a", ragPolicyId: policy.Id);
        var resolver = Resolver(collection: collection, agent: agent);

        var effective = await resolver.ResolveAsync(
            collection.Id,
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.True(effective.HybridSearch.VectorEnabled);
        Assert.Equal(6, effective.HybridSearch.MaxResults);
    }

    [Fact]
    public async Task ResolveAsync_WhenPolicyBelongsToAnotherTenant_IsNotApplied()
    {
        var policy = Policy(
            "tenant-b",
            new HybridSearchConfig { VectorEnabled = false, MaxResults = 2 });
        var collection = Collection(
            "tenant-a",
            new HybridSearchConfig { VectorEnabled = true, MaxResults = 6 });
        var agent = Agent("tenant-a", ragPolicyId: policy.Id);
        var resolver = Resolver(
            collection: collection,
            policy: policy,
            agent: agent);

        var effective = await resolver.ResolveAsync(
            collection.Id,
            "tenant-a",
            agent.Id,
            TestContext.Current.CancellationToken);

        Assert.True(effective.HybridSearch.VectorEnabled);
        Assert.Equal(6, effective.HybridSearch.MaxResults);
    }

    [Fact]
    public async Task ResolveAsync_WhenCollectionMissing_FallsBackToModuleDefaultWithQueryLogOn()
    {
        var resolver = Resolver();

        var effective = await resolver.ResolveAsync(
            Guid.NewGuid(),
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(effective.HybridSearch.VectorEnabled);
        Assert.True(effective.HybridSearch.KeywordEnabled);
        Assert.True(effective.QueryLogEnabled);
    }

    [Fact]
    public async Task ResolveAsync_WithoutAgentOrConfig_KeywordOnlyModuleDefault()
    {
        var collection = Collection("tenant-a");
        var resolver = Resolver(collection: collection);

        var effective = await resolver.ResolveAsync(
            collection.Id,
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(effective.HybridSearch.VectorEnabled);
        Assert.True(effective.HybridSearch.KeywordEnabled);
        Assert.False(effective.HybridSearch.GraphEnabled);
    }
}
