using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class VectorMemoryBackendGenerationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheCollectionNameCarriesTheGenerationFromTheFirstOneOn()
    {
        var gen0 = VectorMemoryBackend.BuildCollectionName("tenant-a", "user-1");

        Assert.Matches(new Regex("^lari_memory_[0-9a-f]{32}$"), gen0);
        Assert.Equal(gen0, VectorMemoryBackend.BuildCollectionName("tenant-a", "user-1", 0));
        Assert.Equal(gen0 + "_g1", VectorMemoryBackend.BuildCollectionName("tenant-a", "user-1", 1));
        Assert.Equal(gen0 + "_g12", VectorMemoryBackend.BuildCollectionName("tenant-a", "user-1", 12));
        Assert.NotEqual(gen0, VectorMemoryBackend.BuildCollectionName("tenant-a", "user-2"));
        Assert.Throws<ArgumentOutOfRangeException>(() => VectorMemoryBackend.BuildCollectionName("tenant-a", "user-1", -1));
    }

    [Fact]
    public async Task SaveAndSearchPinTheModelOfTheProfile()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Model: "model-x"));

        await harness.Backend.SaveAsync(VectorTierHarness.Memory(), Ct);
        var found = await harness.Backend.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct);

        Assert.Single(found);
        Assert.Equal(["model-x", "model-x"], harness.Generator.ModelIds);
    }

    [Fact]
    public async Task WithoutAModelTheModuleKeepsItsOwnConfiguredModel()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);

        await harness.Backend.SaveAsync(VectorTierHarness.Memory(), Ct);

        Assert.Equal([(string?)null], harness.Generator.ModelIds);
    }

    [Fact]
    public async Task SavesAndSearchesUseTheCollectionOfTheActiveGeneration()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetStateAsync(new MemoryEmbeddingProfile(null, "model-2", 4, 2));

        await harness.Backend.SaveAsync(VectorTierHarness.Memory(), Ct);

        Assert.Equal(1, await harness.PointsAsync(2));
        Assert.Equal(0, await harness.PointsAsync(0));
        Assert.Single(await harness.Backend.SearchAsync(VectorTierHarness.Tenant, "user-1", "concise", null, 5, Ct));
        Assert.True(await harness.Backend.ExistsAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct));
    }

    [Fact]
    public async Task TheFirstWriteRecordsTheProfileAndTheCollectionIsGenerationZero()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);

        await harness.Backend.SaveAsync(VectorTierHarness.Memory(), Ct);

        Assert.Equal(1, await harness.PointsAsync(0));
        Assert.NotNull((await harness.States.GetAsync(VectorTierHarness.Tenant, Ct))?.Active);
    }

    [Fact]
    public async Task AVectorOfAnotherLengthThanTheProfileIsRefusedWithBothLengthsNamed()
    {
        var harness = new VectorTierHarness(hostDimensions: 4, generatorLength: 3);
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Dimensions: 5));

        var exception = await Assert.ThrowsAsync<EmbeddingDimensionMismatchException>(
            () => harness.Backend.SaveAsync(VectorTierHarness.Memory(), Ct));

        Assert.Equal(5, exception.ExpectedDimensions);
        Assert.Equal(3, exception.ActualDimensions);
        Assert.Contains("expects 5-dimensional vectors", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, await harness.PointsAsync(0));
    }

    [Fact]
    public async Task SaveToGenerationEmbedsWithThatProfileIntoThatCollection()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetStateAsync(new MemoryEmbeddingProfile(null, null, 4, 0));
        var target = new MemoryEmbeddingProfile(null, "model-new", 4, 1);

        await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory(), target, Ct);

        Assert.Equal(1, await harness.PointsAsync(1));
        Assert.Equal(0, await harness.PointsAsync(0));
        Assert.Equal(["model-new"], harness.Generator.ModelIds);
    }

    [Fact]
    public async Task ADeleteRemovesThePointFromTheActiveAndTheTargetGeneration()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var active = new MemoryEmbeddingProfile(null, null, 4, 1);
        var target = new MemoryEmbeddingProfile(null, "model-new", 4, 2);
        await harness.SetStateAsync(active, VectorTierHarness.RunningRun(target, harness.Clock.GetUtcNow()));
        await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory(), active, Ct);
        await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory(), target, Ct);
        await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory("memory-2", "Another fact."), target, Ct);

        var deleted = await harness.Backend.DeleteAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct);

        Assert.True(deleted);
        Assert.Equal(0, await harness.PointsAsync(1));
        Assert.Equal(1, await harness.PointsAsync(2));
        Assert.False(await harness.Backend.DeleteAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct));
    }

    [Fact]
    public async Task ADeleteAlsoRemovesThePointFromAGenerationThatWaitsToBeDropped_AndFromTheTargetOfAFailedRun()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var old = new MemoryEmbeddingProfile(null, null, 4, 0);
        var active = new MemoryEmbeddingProfile(null, "model-2", 4, 1);
        var failedTarget = new MemoryEmbeddingProfile(null, "model-3", 4, 2);
        var failed = new MemoryReindexRun("run-1", MemoryReindexMode.Reindex, failedTarget, MemoryReindexState.Failed, harness.Clock.GetUtcNow(), harness.Clock.GetUtcNow(), "admin")
        {
            ErrorCode = "jobs_dead"
        };
        await harness.States.UpsertAsync(
            new MemoryEmbeddingState(VectorTierHarness.Tenant, active, failed, harness.Clock.GetUtcNow())
            {
                PendingPurges = [new MemoryGenerationPurge(0, harness.Clock.GetUtcNow().AddMinutes(5))]
            },
            Ct);
        foreach (var profile in new[] { old, active, failedTarget })
        {
            await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory(), profile, Ct);
        }

        var deleted = await harness.Backend.DeleteAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct);

        Assert.True(deleted);
        Assert.Equal(0, await harness.PointsAsync(0));
        Assert.Equal(0, await harness.PointsAsync(1));
        Assert.Equal(0, await harness.PointsAsync(2));
    }

    [Fact]
    public async Task ADelete_DoesNotNeedTheEmbeddingModule_ToBeEnabled()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var active = new MemoryEmbeddingProfile("disabled-module", null, 4, 0);
        await harness.SetStateAsync(active);
        await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory(), active, Ct);
        Assert.Equal(1, await harness.PointsAsync(0));

        // The tenant disabled the embedding module afterwards: every factory call that builds a service for it throws.
        var factory = new Mock<IRagServiceFactory>();
        factory
            .Setup(f => f.CreateAsync(
                It.IsAny<IVectorStore>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Lari.AI.Core.Billing.Domain.EmbeddingUsagePurposes>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ModuleNotEnabledException("disabled-module"));
        var backend = new VectorMemoryBackend(
            harness.FlakyStore, new Mock<IRagService>().Object, 4, new SingleStoreResolver(harness.FlakyStore), factory.Object,
            profileResolver: harness.Resolver);

        var deleted = await backend.DeleteAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct);
        await backend.DeleteGenerationAsync(VectorTierHarness.Tenant, "user-1", 0, Ct);

        Assert.True(deleted);
        Assert.Equal(0, await harness.PointsAsync(0));
        Assert.Null(await harness.Store.GetCollectionInfoAsync(VectorMemoryBackend.BuildCollectionName(VectorTierHarness.Tenant, "user-1", 0), Ct));
    }

    [Fact]
    public async Task ADeleteTriesEveryGenerationAndThenReportsTheFailure()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var active = new MemoryEmbeddingProfile(null, null, 4, 0);
        await harness.SetStateAsync(active);
        await harness.Backend.SaveToGenerationAsync(VectorTierHarness.Memory(), active, Ct);
        harness.FlakyStore.Down = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Backend.DeleteAsync(VectorTierHarness.Tenant, "user-1", "memory-1", Ct));
    }
}
