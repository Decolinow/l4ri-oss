using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Contract for <see cref="ICapabilityBackendBindingStore"/> (Phase 6,
/// the distribution contract §3.4): the
/// (tenant, category, capability) → module-name binding is a first-class,
/// idempotent row — scoped on all three keys and overwriteable.
/// </summary>
public abstract class CapabilityBackendBindingStoreContractTests : IAsyncLifetime
{
    private ICapabilityBackendBindingStore? _store;

    protected abstract Task<ICapabilityBackendBindingStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoBindingExists_ReturnsNull()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");

        var bound = await store.GetAsync(
            tenantId, ModuleCategory.VectorStorage, "retrieval", TestContext.Current.CancellationToken);

        Assert.Null(bound);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheModuleName()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");

        await store.UpsertAsync(
            tenantId, ModuleCategory.GraphStorage, "memory", "neo4j-b", TestContext.Current.CancellationToken);
        var bound = await store.GetAsync(
            tenantId, ModuleCategory.GraphStorage, "memory", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j-b", bound);
    }

    [Fact]
    public async Task Bindings_AreScopedByTenantCategoryAndCapability()
    {
        var store = RequireStore();
        var tenantA = NewId("tenant");
        var tenantB = NewId("tenant");

        await store.UpsertAsync(
            tenantA, ModuleCategory.VectorStorage, "retrieval", "qdrant-rag-a", TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            tenantA, ModuleCategory.VectorStorage, "memory", "qdrant-memory-a", TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            tenantB, ModuleCategory.VectorStorage, "retrieval", "qdrant-rag-b", TestContext.Current.CancellationToken);

        Assert.Equal("qdrant-rag-a", await store.GetAsync(tenantA, ModuleCategory.VectorStorage, "retrieval", TestContext.Current.CancellationToken));
        Assert.Equal("qdrant-memory-a", await store.GetAsync(tenantA, ModuleCategory.VectorStorage, "memory", TestContext.Current.CancellationToken));
        Assert.Equal("qdrant-rag-b", await store.GetAsync(tenantB, ModuleCategory.VectorStorage, "retrieval", TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync(tenantA, ModuleCategory.GraphStorage, "retrieval", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_OverwritesPreviousBinding()
    {
        var store = RequireStore();
        var tenantId = NewId("tenant");

        await store.UpsertAsync(
            tenantId, ModuleCategory.GraphStorage, "retrieval", "neo4j-a", TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            tenantId, ModuleCategory.GraphStorage, "retrieval", "neo4j-b", TestContext.Current.CancellationToken);

        var bound = await store.GetAsync(
            tenantId, ModuleCategory.GraphStorage, "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("neo4j-b", bound);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyThisTenantBindingsAcrossCategoriesAndCapabilities()
    {
        var store = RequireStore();
        var tenantA = NewId("tenant");
        var tenantB = NewId("tenant");

        await store.UpsertAsync(
            tenantA, ModuleCategory.VectorStorage, "retrieval", "qdrant-rag-a", TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            tenantA, ModuleCategory.VectorStorage, "memory", "qdrant-memory-a", TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            tenantA, ModuleCategory.GraphStorage, "retrieval", "neo4j-a", TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            tenantB, ModuleCategory.VectorStorage, "retrieval", "qdrant-rag-b", TestContext.Current.CancellationToken);

        var bindings = await store.ListAsync(tenantA, TestContext.Current.CancellationToken);

        Assert.Equal(3, bindings.Count);
        Assert.Contains(bindings, b => b.Category == ModuleCategory.VectorStorage && b.Capability == "retrieval" && b.ModuleName == "qdrant-rag-a");
        Assert.Contains(bindings, b => b.Category == ModuleCategory.VectorStorage && b.Capability == "memory" && b.ModuleName == "qdrant-memory-a");
        Assert.Contains(bindings, b => b.Category == ModuleCategory.GraphStorage && b.Capability == "retrieval" && b.ModuleName == "neo4j-a");
        Assert.DoesNotContain(bindings, b => b.ModuleName == "qdrant-rag-b");
        Assert.All(bindings, b => Assert.Equal(tenantA, b.TenantId));

        var otherTenantBindings = await store.ListAsync(tenantB, TestContext.Current.CancellationToken);
        var binding = Assert.Single(otherTenantBindings);
        Assert.Equal("qdrant-rag-b", binding.ModuleName);
    }

    private static string NewId(string prefix) => $"{prefix}-contract-{Guid.NewGuid():N}";

    private ICapabilityBackendBindingStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
