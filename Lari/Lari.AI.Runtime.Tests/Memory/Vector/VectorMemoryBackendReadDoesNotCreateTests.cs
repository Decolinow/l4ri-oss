using Lari.AI.Runtime.Memory.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class VectorMemoryBackendReadDoesNotCreateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SearchForAUserWithoutMemoriesCreatesNoCollectionAndFindsNothing()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);

        var found = await harness.Backend.SearchAsync(VectorTierHarness.Tenant, "never-saved", "anything", null, 5, Ct);

        Assert.Empty(found);
        var name = VectorMemoryBackend.BuildCollectionName(VectorTierHarness.Tenant);
        Assert.Null(await harness.Store.GetCollectionInfoAsync(name, Ct));
        Assert.Empty(harness.Generator.ModelIds);
    }

    [Fact]
    public async Task ExistsForAUserWithoutMemoriesIsFalseAndCreatesNoCollection()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);

        var exists = await harness.Backend.ExistsAsync(VectorTierHarness.Tenant, "never-saved", "memory-1", Ct);

        Assert.False(exists);
        var name = VectorMemoryBackend.BuildCollectionName(VectorTierHarness.Tenant);
        Assert.Null(await harness.Store.GetCollectionInfoAsync(name, Ct));
    }

    [Fact]
    public async Task AfterASaveTheSameUserIsSearchableAndExists()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.Backend.SaveAsync(VectorTierHarness.Memory(), Ct);

        var found = await harness.Backend.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct);

        Assert.Single(found);
        Assert.True(await harness.Backend.ExistsAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct));
    }
}
