using Lari.AI.VectorStorage.InMemory.Storage;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class VectorMemoryBackendTenantCollectionTests
{
    private const string Tenant = VectorTierHarness.Tenant;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<VectorTierHarness> TwoUsersAsync()
    {
        var harness = new VectorTierHarness();
        await harness.Backend.SaveAsync(VectorTierHarness.Memory("memory-1"), Ct);
        await harness.Backend.SaveAsync(VectorTierHarness.Memory("memory-2") with { UserId = "user-2" }, Ct);
        return harness;
    }

    private static async Task<long?> PointsOfCollectionAsync(VectorTierHarness harness, string name)
        => (await harness.Store.GetCollectionInfoAsync(name, Ct))?.Points;

    [Fact]
    public async Task AfterTheTenantMovesToAnotherStore_TheCollectionIsCreatedThereToo()
    {
        var generator = new RecordingEmbeddingGenerator(4);
        var first = new InMemoryVectorStore();
        // A store that, like Qdrant, only holds what was created in it.
        var second = new Moq.Mock<IVectorStore>();
        var resolver = new SwitchableStoreResolver { Store = first };
        var backend = new VectorMemoryBackend(
            first, new DefaultRagService(first, generator), 4, resolver, new DefaultRagServiceFactory(generator));
        await backend.SaveAsync(VectorTierHarness.Memory("memory-1"), Ct);

        resolver.Store = second.Object;
        await backend.SaveAsync(VectorTierHarness.Memory("memory-2"), Ct);

        second.Verify(
            store => store.CreateCollectionAsync(
                VectorMemoryBackend.BuildCollectionName(Tenant, 0), 4, Moq.It.IsAny<VectorDistance>(), Moq.It.IsAny<CancellationToken>()),
            Moq.Times.Once);
    }

    private sealed class SwitchableStoreResolver : IVectorStoreResolver
    {
        public required IVectorStore Store { get; set; }

        public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Store);
    }

    [Fact]
    public async Task TheUsersOfATenantShareOneCollection_AndEachFindsOnlyTheirOwnMemories()
    {
        var harness = await TwoUsersAsync();

        var mine = await harness.Backend.SearchAsync(Tenant, "user-1", "concise", null, 10, Ct);

        Assert.Equal("memory-1", Assert.Single(mine).Id);
        Assert.False(await harness.Backend.ExistsAsync(Tenant, "user-1", "memory-2", Ct));
        foreach (var user in new[] { "user-1", "user-2" })
        {
            Assert.Null(await PointsOfCollectionAsync(harness, VectorMemoryBackend.BuildUserCollectionName(Tenant, user)));
        }
    }

    [Fact]
    public async Task AUserCannotDeleteTheMemoryOfAnotherUser()
    {
        var harness = await TwoUsersAsync();

        Assert.False(await harness.Backend.DeleteAsync(Tenant, "user-1", "memory-2", Ct));
        Assert.True(await harness.Backend.ExistsAsync(Tenant, "user-2", "memory-2", Ct));
    }

    [Fact]
    public async Task ErasingAUserLeavesTheMemoriesOfTheOthers()
    {
        var harness = await TwoUsersAsync();

        await harness.Backend.DeleteAllForUserAsync(Tenant, "user-1", Ct);

        Assert.Empty(await harness.Backend.SearchAsync(Tenant, "user-1", "concise", null, 10, Ct));
        Assert.Single(await harness.Backend.SearchAsync(Tenant, "user-2", "concise", null, 10, Ct));
    }

    [Fact]
    public async Task MemoriesInTheFormerCollectionOfAUserAreStillFoundAndErased()
    {
        var harness = new VectorTierHarness();
        var former = VectorMemoryBackend.BuildUserCollectionName(Tenant, "user-1");
        var memory = VectorTierHarness.Memory("old-memory");
        await harness.Backend.SaveAsync(memory, Ct);
        var shared = VectorMemoryBackend.BuildCollectionName(Tenant, 0);
        var point = Assert.Single(await harness.Store.GetPointsAsync(shared, ["old-memory"], includeVectors: true, Ct));
        await harness.Store.DeleteCollectionAsync(shared, Ct);
        await harness.Store.CreateCollectionAsync(former, 4, cancellationToken: Ct);
        await harness.Store.UpsertAsync(former, [new(point.Id, point.Vector!.Value, point.Metadata)], Ct);
        var fresh = new VectorTierHarness();
        var backend = new VectorMemoryBackend(harness.Store, new Lari.AI.Runtime.Retrieval.Application.DefaultRagService(harness.Store, fresh.Generator), 4);

        Assert.Equal("old-memory", Assert.Single(await backend.SearchAsync(Tenant, "user-1", "concise", null, 5, Ct)).Id);
        Assert.True(await backend.ExistsAsync(Tenant, "user-1", "old-memory", Ct));

        await backend.DeleteAllForUserAsync(Tenant, "user-1", Ct);

        Assert.Null(await PointsOfCollectionAsync(harness, former));
    }
}
