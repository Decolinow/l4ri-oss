using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

public sealed class ModuleDerivedSearchConfigProviderTests
{
    [Fact]
    public async Task GetDefaultAsync_WhenNoModulesRegistered_KeywordOnlyDefault()
    {
        var provider = new ModuleDerivedSearchConfigProvider(
            new InMemoryModuleRegistry([]),
            new InMemoryModuleEnablementStore());

        var config = await provider.GetDefaultAsync(
            "tenant-a",
            TestContext.Current.CancellationToken);

        Assert.False(config.VectorEnabled);
        Assert.True(config.KeywordEnabled);
        Assert.False(config.GraphEnabled);
        Assert.Equal(FusionStrategyKind.ReciprocalRankFusion, config.FusionType);
        Assert.Equal(5, config.MaxResults);
    }

    [Fact]
    public async Task GetDefaultAsync_WhenVectorModuleEnabled_EnablesVector()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(
                "tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        var provider = new ModuleDerivedSearchConfigProvider(moduleRegistry, enablement);

        var config = await provider.GetDefaultAsync(
            "tenant-a",
            TestContext.Current.CancellationToken);

        Assert.True(config.VectorEnabled);
        Assert.True(config.KeywordEnabled);
        Assert.False(config.GraphEnabled);
    }

    [Fact]
    public async Task GetDefaultAsync_WhenGraphModuleEnabled_EnablesGraph()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j-graph", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(
                "tenant-a", "neo4j-graph", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        var provider = new ModuleDerivedSearchConfigProvider(moduleRegistry, enablement);

        var config = await provider.GetDefaultAsync(
            "tenant-a",
            TestContext.Current.CancellationToken);

        Assert.False(config.VectorEnabled);
        Assert.True(config.KeywordEnabled);
        Assert.True(config.GraphEnabled);
    }

    [Fact]
    public async Task GetDefaultAsync_WhenModulesRegisteredButDisabled_KeywordOnlyDefault()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
            new ModuleDescriptor("neo4j-graph", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var provider = new ModuleDerivedSearchConfigProvider(
            moduleRegistry,
            new InMemoryModuleEnablementStore());

        var config = await provider.GetDefaultAsync(
            "tenant-a",
            TestContext.Current.CancellationToken);

        Assert.False(config.VectorEnabled);
        Assert.True(config.KeywordEnabled);
        Assert.False(config.GraphEnabled);
    }

    [Fact]
    public async Task GetDefaultAsync_WhenAnyVectorModuleEnabled_EnablesVectorForThatTenantOnly()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
            new ModuleDescriptor("mongo-vector", ModuleCategory.VectorStorage, "MongoDB")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(
                "tenant-a", "mongo-vector", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        var provider = new ModuleDerivedSearchConfigProvider(moduleRegistry, enablement);

        var enabledTenant = await provider.GetDefaultAsync(
            "tenant-a",
            TestContext.Current.CancellationToken);
        var disabledTenant = await provider.GetDefaultAsync(
            "tenant-b",
            TestContext.Current.CancellationToken);

        Assert.True(enabledTenant.VectorEnabled);
        Assert.False(disabledTenant.VectorEnabled);
        Assert.True(disabledTenant.KeywordEnabled);
    }
}
