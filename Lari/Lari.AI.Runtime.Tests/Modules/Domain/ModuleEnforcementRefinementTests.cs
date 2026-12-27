using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

public class ModuleGatedAgentRegistryTests
{
    private static AgentDefinition CreateAgent(string name, string tenantId = "t1", string chatClientName = "")
    {
        var agent = AgentDefinitions.CreateDefault(
            name: name,
            description: "test",
            chatClientName: chatClientName);
        return agent with { TenantId = tenantId };
    }

    [Fact]
    public async Task RegisterAsync_WhenChatClientModuleIsEnabled_PassesThrough()
    {
        var inner = new InMemoryAgentRegistry();
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "openrouter", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await inner.RegisterAsync(CreateAgent("seed", chatClientName: "openrouter"), TestContext.Current.CancellationToken);

        var registry = new ModuleGatedAgentRegistry(inner, enablement);
        await registry.RegisterAsync(CreateAgent("test", chatClientName: "openrouter"), TestContext.Current.CancellationToken);

        var agents = await registry.ListAsync("t1", TestContext.Current.CancellationToken);
        Assert.Contains(agents, a => a.Name == "test");
    }

    [Fact]
    public async Task RegisterAsync_WhenChatClientModuleIsDisabled_ThrowsModuleNotEnabledException()
    {
        var inner = new InMemoryAgentRegistry();
        var enablement = new InMemoryModuleEnablementStore();
        var registry = new ModuleGatedAgentRegistry(inner, enablement);

        var ex = await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            registry.RegisterAsync(CreateAgent("test", chatClientName: "openrouter"), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("openrouter", ex.ModuleName);
    }

    /// <summary>
    /// R3.3-R3.5: a rejected registration must never
    /// reach the inner store — otherwise a disabled module's agent still
    /// gets persisted even though the caller was told it failed.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WhenChatClientModuleIsDisabled_NeverCallsInner()
    {
        var inner = new InMemoryAgentRegistry();
        var enablement = new InMemoryModuleEnablementStore();
        var registry = new ModuleGatedAgentRegistry(inner, enablement);

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            registry.RegisterAsync(CreateAgent("test", chatClientName: "openrouter"), TestContext.Current.CancellationToken).AsTask());

        var innerAgents = await inner.ListAsync("t1", TestContext.Current.CancellationToken);
        Assert.DoesNotContain(innerAgents, a => a.Name == "test");
    }

    [Fact]
    public async Task RegisterAsync_WhenChatClientNameIsNull_PassesThrough()
    {
        var inner = new InMemoryAgentRegistry();
        var enablement = new InMemoryModuleEnablementStore();
        var registry = new ModuleGatedAgentRegistry(inner, enablement);

        await registry.RegisterAsync(CreateAgent("test"), TestContext.Current.CancellationToken);

        var agents = await registry.ListAsync("t1", TestContext.Current.CancellationToken);
        Assert.Contains(agents, a => a.Name == "test");
    }

    [Fact]
    public async Task GetAsync_DelegatesToInner()
    {
        var inner = new InMemoryAgentRegistry();
        var enablement = new InMemoryModuleEnablementStore();
        var seed = CreateAgent("seed", chatClientName: "openrouter");
        await inner.RegisterAsync(seed, TestContext.Current.CancellationToken);

        var registry = new ModuleGatedAgentRegistry(inner, enablement);
        var agent = await registry.GetAsync(seed.Id, seed.TenantId, seed.VersionId, TestContext.Current.CancellationToken);

        Assert.NotNull(agent);
        Assert.Equal("seed", agent!.Name);
    }
}

public class ModuleGatedRagCatalogStoreTests
{
    private static RagCollectionRecord CreateCollection(string tenantId = "t1", string name = "test-coll")
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            Description = "test",
            VectorStoreName = "qdrant",
            EmbeddingDimensions = 1536,
            IsEnabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    private static RagDocumentRecord CreateDocument(string tenantId = "t1")
        => new(
            Id: Guid.NewGuid(),
            TenantId: tenantId,
            CollectionId: Guid.NewGuid(),
            Title: "test-doc",
            Description: "test",
            Tags: [],
            Importance: 1,
            FileName: "test.txt",
            ContentType: "text/plain",
            Content: "test content",
            Status: RagDocumentStatus.Ready,
            ChunkIds: [],
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private static (ModuleGatedRagCatalogStore Store, InMemoryRagCatalogStore Inner) CreateGatedStore(bool enabled)
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        if (enabled)
        {
            enablement.UpsertAsync(
                new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"),
                CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        return (new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement), inner);
    }

    [Fact]
    public async Task IngestionClaimMethods_WhenVectorStorageIsEnabled_ForwardToTheInnerStore()
    {
        var (store, inner) = CreateGatedStore(enabled: true);
        var document = CreateDocument() with { Status = RagDocumentStatus.Processing };
        await inner.UpsertDocumentAsync(document, TestContext.Current.CancellationToken);
        var now = DateTimeOffset.UtcNow;

        var claimed = await store.TryClaimDocumentAsync(
            document.Id, "t1", "worker-1", now, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        var renewed = await store.RenewClaimAsync(
            document.Id, "t1", "worker-1", now.AddMinutes(5), 3, TestContext.Current.CancellationToken);
        var listed = await store.ListDocumentsByStatusAsync(
            "t1", RagDocumentStatus.Processing, 10, TestContext.Current.CancellationToken);

        Assert.Equal("worker-1", claimed!.ClaimedBy);
        Assert.True(renewed);
        Assert.Equal(3, Assert.Single(listed).ChunksDone);
    }

    [Fact]
    public async Task IngestionClaimWrites_WhenNoVectorStorageModuleIsEnabled_ThrowModuleNotEnabledAndNeverReachTheInnerStore()
    {
        var (store, inner) = CreateGatedStore(enabled: false);
        var document = CreateDocument() with { Status = RagDocumentStatus.Processing };
        await inner.UpsertDocumentAsync(document, TestContext.Current.CancellationToken);
        var now = DateTimeOffset.UtcNow;

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() => store.TryClaimDocumentAsync(
            document.Id, "t1", "worker-1", now, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<ModuleNotEnabledException>(() => store.RenewClaimAsync(
            document.Id, "t1", "worker-1", now.AddMinutes(5), 3, TestContext.Current.CancellationToken).AsTask());

        Assert.Null((await inner.GetDocumentAsync(document.Id, "t1", TestContext.Current.CancellationToken))!.ClaimedBy);
        Assert.Single(await store.ListDocumentsByStatusAsync(
            "t1", RagDocumentStatus.Processing, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertCollectionAsync_WhenVectorStorageIsEnabled_PassesThrough()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);

        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);
        var collection = CreateCollection();

        await store.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);
        var collections = await store.ListCollectionsAsync("t1", TestContext.Current.CancellationToken);
        Assert.Contains(collections, c => c.Id == collection.Id);
    }

    [Fact]
    public async Task UpsertCollectionAsync_WhenNoVectorStorageModuleIsEnabled_ThrowsModuleNotEnabledException()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();

        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);

        var ex = await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            store.UpsertCollectionAsync(CreateCollection(), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("qdrant", ex.ModuleName);
    }

    /// <summary>
    /// R3.3-R3.5: a rejected upsert must never reach the
    /// inner catalog store — otherwise a disabled tenant's collection still
    /// gets persisted even though the caller was told it failed.
    /// </summary>
    [Fact]
    public async Task UpsertCollectionAsync_WhenNoVectorStorageModuleIsEnabled_NeverCallsInner()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);
        var collection = CreateCollection();

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            store.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken).AsTask());

        Assert.Null(await inner.GetCollectionAsync(collection.Id, "t1", TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// R3.3-R3.5 audit finding: <c>UpsertDocumentAsync</c> was never guarded
    /// (only <c>UpsertCollectionAsync</c> was), even though both are the
    /// same class of write. In the current wiring <c>DefaultRagManagementService</c>
    /// already guards before calling either, so this was latent, not
    /// exploitable through the reference host today — but any future direct
    /// caller of <c>IRagCatalogStore</c> would have silently ingested a
    /// document for a tenant with no vector storage enabled.
    /// </summary>
    [Fact]
    public async Task UpsertDocumentAsync_WhenNoVectorStorageModuleIsEnabled_ThrowsModuleNotEnabledException()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);
        var document = CreateDocument();

        var ex = await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            store.UpsertDocumentAsync(document, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("qdrant", ex.ModuleName);
        Assert.Null(await inner.GetDocumentAsync(document.Id, "t1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertDocumentAsync_WhenVectorStorageModuleIsEnabled_PassesThrough()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);
        var document = CreateDocument();

        await store.UpsertDocumentAsync(document, TestContext.Current.CancellationToken);

        Assert.NotNull(await inner.GetDocumentAsync(document.Id, "t1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertCollectionAsync_WhenNoVectorStorageModulesRegistered_PassesThrough()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([]);
        var enablement = new InMemoryModuleEnablementStore();

        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);
        var collection = CreateCollection();

        await store.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);
        var collections = await store.ListCollectionsAsync("t1", TestContext.Current.CancellationToken);
        Assert.Contains(collections, c => c.Id == collection.Id);
    }

    [Fact]
    public async Task GetCollectionAsync_DelegatesToInner()
    {
        var inner = new InMemoryRagCatalogStore();
        var moduleRegistry = new InMemoryModuleRegistry([]);
        var enablement = new InMemoryModuleEnablementStore();
        var collection = CreateCollection();
        await inner.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        var store = new ModuleGatedRagCatalogStore(inner, moduleRegistry, enablement);
        var result = await store.GetCollectionAsync(collection.Id, "t1", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }
}

public class DefaultActiveVectorStoreProviderTests
{
    [Fact]
    public async Task GetActiveVectorStoreAsync_WhenConfigStoreSetAndModuleEnabled_ReturnsConfiguredValue()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_vector_store", "qdrant",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, configStore);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant", result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_WhenConfigStoreSetButModuleDisabled_FallsBack()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_WhenEnabledVectorStorageExists_ReturnsIt()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant", result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_WhenNoVectorStorageEnabled_ReturnsNull()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_BindingStoreWinsOverLegacyConfigKey()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant-a", ModuleCategory.VectorStorage, "Qdrant A"),
            new ModuleDescriptor("qdrant-b", ModuleCategory.VectorStorage, "Qdrant B")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant-a", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant-b", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_vector_store", "qdrant-a",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        await bindingStore.UpsertAsync(
            "t1", ModuleCategory.VectorStorage, "retrieval", "qdrant-b", TestContext.Current.CancellationToken);

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, configStore, bindingStore);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant-b", result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_BindingStoreUnbound_FallsBackToLegacyConfigKey()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_vector_store", "qdrant",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveVectorStoreProvider(
            moduleRegistry, enablement, configStore, new InMemoryCapabilityBackendBindingStore());
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant", result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_BindingStoreBoundToDisabledModule_FallsThrough()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant-a", ModuleCategory.VectorStorage, "Qdrant A"),
            new ModuleDescriptor("qdrant-b", ModuleCategory.VectorStorage, "Qdrant B")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant-b", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        await bindingStore.UpsertAsync(
            "t1", ModuleCategory.VectorStorage, "retrieval", "qdrant-a", TestContext.Current.CancellationToken);

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, bindingStore: bindingStore);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant-b", result);
    }

    [Fact]
    public async Task GetActiveVectorStoreAsync_BindingStoreBoundToWrongCategory_Ignored()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j"),
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        await bindingStore.UpsertAsync(
            "t1", ModuleCategory.GraphStorage, "retrieval", "neo4j", TestContext.Current.CancellationToken);

        var provider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, bindingStore: bindingStore);
        var result = await provider.GetActiveVectorStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant", result);
    }
}

/// <summary>Which vector store serves a tenant that has both the process-local store and a persistent one enabled.</summary>
public class PersistentVectorStorePreferenceTests
{
    private const string Tenant = "t1";

    [Fact]
    public async Task APersistentStoreWinsOverAProcessLocalOneRegisteredFirst()
        => Assert.Equal("qdrant", await ResolveAsync(["in-memory-vector", "qdrant"]));

    [Fact]
    public async Task TheProcessLocalStoreServesATenantWithNoPersistentOneEnabled()
        => Assert.Equal("in-memory-vector", await ResolveAsync(["in-memory-vector"]));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExplicitChoiceOfTheTenantStillWins(bool binding)
        => Assert.Equal("in-memory-vector", await ResolveAsync(
            ["in-memory-vector", "qdrant"], binding ? "in-memory-vector" : null, binding ? null : "in-memory-vector"));

    private static async Task<string?> ResolveAsync(string[] enabled, string? bound = null, string? stored = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var services = new ServiceCollection().AddLariInMemoryVectorStore();
        using var provider = services.BuildServiceProvider();
        var moduleRegistry = new InMemoryModuleRegistry(
            [.. provider.GetServices<ModuleDescriptor>(), new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        foreach (var name in enabled)
        {
            await enablement.UpsertAsync(
                new ModuleEnablementRecord(Tenant, name, true, DateTimeOffset.UtcNow, "test"), cancellationToken);
        }

        var bindings = new InMemoryCapabilityBackendBindingStore();
        if (bound is not null)
        {
            await bindings.UpsertAsync(Tenant, ModuleCategory.VectorStorage, "retrieval", bound, cancellationToken);
        }

        var config = new InMemoryModuleConfigStore();
        if (stored is not null)
        {
            await config.UpsertAsync(new ModuleConfigValue(
                Tenant, "_system", "active_vector_store", stored,
                IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), cancellationToken);
        }

        return await new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, config, bindings)
            .GetActiveVectorStoreAsync(Tenant, "retrieval", cancellationToken);
    }
}

/// <summary>
/// Phase 6.2 (the distribution contract §3.2):
/// the graph-side twin of <see cref="DefaultActiveVectorStoreProviderTests"/>.
/// </summary>
public class DefaultActiveGraphStoreProviderTests
{
    [Fact]
    public async Task GetActiveGraphStoreAsync_CapabilityScopedConfigWinsOverLegacyKey()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j-a", ModuleCategory.GraphStorage, "Neo4j A"),
            new ModuleDescriptor("neo4j-b", ModuleCategory.GraphStorage, "Neo4j B")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j-a", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j-b", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_graph_store:retrieval", "neo4j-a",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_graph_store:memory", "neo4j-b",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement, configStore);
        var retrieval = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);
        var memory = await provider.GetActiveGraphStoreAsync("t1", "memory", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j-a", retrieval);
        Assert.Equal("neo4j-b", memory);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_LegacyKeyStillHonored_WhenCapabilityScopedKeyAbsent()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_graph_store", "neo4j",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement, configStore);
        var result = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j", result);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_WhenConfigStoreSetButModuleDisabled_FallsBack()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement);
        var result = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_WhenEnabledGraphStorageExists_ReturnsIt()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement);
        var result = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j", result);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_WhenNoGraphStorageEnabled_ReturnsNull()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement);
        var result = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_BindingStoreResolvesTwoCapabilitiesToDifferentClusters()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j-a", ModuleCategory.GraphStorage, "Neo4j A"),
            new ModuleDescriptor("neo4j-b", ModuleCategory.GraphStorage, "Neo4j B")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j-a", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j-b", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        await bindingStore.UpsertAsync(
            "t1", ModuleCategory.GraphStorage, "retrieval", "neo4j-a", TestContext.Current.CancellationToken);
        await bindingStore.UpsertAsync(
            "t1", ModuleCategory.GraphStorage, "memory", "neo4j-b", TestContext.Current.CancellationToken);

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement, bindingStore: bindingStore);
        var retrieval = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);
        var memory = await provider.GetActiveGraphStoreAsync("t1", "memory", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j-a", retrieval);
        Assert.Equal("neo4j-b", memory);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_BindingStoreUnbound_FallsBackToLegacyConfigKey()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "t1", "_system", "active_graph_store", "neo4j",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), TestContext.Current.CancellationToken);

        var provider = new DefaultActiveGraphStoreProvider(
            moduleRegistry, enablement, configStore, new InMemoryCapabilityBackendBindingStore());
        var result = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j", result);
    }

    [Fact]
    public async Task GetActiveGraphStoreAsync_BindingStoreBoundToWrongCategory_Ignored()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "qdrant", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("t1", "neo4j", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        await bindingStore.UpsertAsync(
            "t1", ModuleCategory.VectorStorage, "retrieval", "qdrant", TestContext.Current.CancellationToken);

        var provider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablement, bindingStore: bindingStore);
        var result = await provider.GetActiveGraphStoreAsync("t1", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j", result);
    }
}
