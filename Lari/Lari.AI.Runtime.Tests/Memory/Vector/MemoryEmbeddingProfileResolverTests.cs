using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Vector;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class MemoryEmbeddingProfileResolverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFirstVectorWriteRecordsThePolicyProfileAsGenerationZero()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy("embed-a", "model-1", 8));

        var resolution = await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, forWrite: true, Ct);

        Assert.True(resolution.Recorded);
        Assert.Equal(new MemoryEmbeddingProfile("embed-a", "model-1", 8, 0), resolution.Profile);
        var stored = await harness.States.GetAsync(VectorTierHarness.Tenant, Ct);
        Assert.Equal(resolution.Profile, stored!.Active);
    }

    [Fact]
    public async Task ASearchUsesThePolicyButNeverRecordsIt()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Dimensions: 8));

        var resolution = await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, forWrite: false, Ct);

        Assert.False(resolution.Recorded);
        Assert.Equal(8, resolution.Profile.Dimensions);
        Assert.Null(await harness.States.GetAsync(VectorTierHarness.Tenant, Ct));
    }

    [Fact]
    public async Task WithoutAPolicyTheHostDefaultIsUsed()
    {
        var states = new Lari.AI.Runtime.Memory.Vector.InMemoryMemoryEmbeddingStateStore();
        var resolver = new MemoryEmbeddingProfileResolver(states, policies: null, hostDimensions: 1536, hostModule: "host-embed");

        var resolution = await resolver.ResolveAsync("tenant-x", forWrite: true, Ct);

        Assert.Equal(new MemoryEmbeddingProfile("host-embed", null, 1536, 0), resolution.Profile);
    }

    [Fact]
    public async Task TheRecordedProfileWinsOverAPolicyThatWaitsForAReindex()
    {
        var harness = new VectorTierHarness();
        var recorded = new MemoryEmbeddingProfile("embed-a", "model-1", 8, 2);
        await harness.SetStateAsync(recorded);
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy("embed-b", "model-2", 16));

        var forWrite = await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, forWrite: true, Ct);
        var forSearch = await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, forWrite: false, Ct);

        Assert.Equal(recorded, forWrite.Profile);
        Assert.Equal(recorded, forSearch.Profile);
        Assert.True(forWrite.Recorded);
    }

    [Fact]
    public async Task ARunningReindexExposesItsTargetOnlyWhileItRuns()
    {
        var harness = new VectorTierHarness();
        var active = new MemoryEmbeddingProfile(null, null, 4, 0);
        var target = new MemoryEmbeddingProfile("embed-b", null, 8, 1);
        await harness.SetStateAsync(active, VectorTierHarness.RunningRun(target, harness.Clock.GetUtcNow()));

        Assert.Equal(target, (await harness.Resolver.ResolveFreshAsync(VectorTierHarness.Tenant, Ct)).RunTarget);

        var cancelled = VectorTierHarness.RunningRun(target, harness.Clock.GetUtcNow()) with { State = MemoryReindexState.Cancelled };
        await harness.SetStateAsync(active, cancelled);
        Assert.Null((await harness.Resolver.ResolveFreshAsync(VectorTierHarness.Tenant, Ct)).RunTarget);
    }

    [Fact]
    public async Task AnAnswerIsCachedUntilItsLifetimeEndsOrItIsInvalidated()
    {
        var harness = new VectorTierHarness();
        await harness.SetStateAsync(new MemoryEmbeddingProfile(null, null, 4, 0));
        Assert.Equal(0, (await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, false, Ct)).Profile.Generation);

        await harness.SetStateAsync(new MemoryEmbeddingProfile(null, "new", 4, 1));

        // Still the cached answer inside the lifetime.
        Assert.Equal(0, (await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, false, Ct)).Profile.Generation);

        harness.Resolver.Invalidate(VectorTierHarness.Tenant);
        Assert.Equal(1, (await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, false, Ct)).Profile.Generation);

        await harness.SetStateAsync(new MemoryEmbeddingProfile(null, "newer", 4, 2));
        harness.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(2, (await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, false, Ct)).Profile.Generation);
    }

    [Fact]
    public async Task ACachedNotRecordedAnswerIsNotReusedByAWrite()
    {
        var harness = new VectorTierHarness();
        await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, forWrite: false, Ct);

        var write = await harness.Resolver.ResolveAsync(VectorTierHarness.Tenant, forWrite: true, Ct);

        Assert.True(write.Recorded);
        Assert.NotNull((await harness.States.GetAsync(VectorTierHarness.Tenant, Ct))?.Active);
    }

    [Fact]
    public async Task WhenAnotherInstanceRecordsFirstItsProfileIsUsed()
    {
        var states = new RacingStateStore();
        var resolver = new MemoryEmbeddingProfileResolver(states, policies: null, hostDimensions: 4);

        var resolution = await resolver.ResolveAsync("tenant-race", forWrite: true, Ct);

        // The other instance recorded generation 3 between the read and the write: the loser reads again and adopts it.
        Assert.Equal(3, resolution.Profile.Generation);
        Assert.Equal("other-instance", resolution.Profile.Module);
    }

    private sealed class RacingStateStore : IMemoryEmbeddingStateStore
    {
        private readonly Lari.AI.Runtime.Memory.Vector.InMemoryMemoryEmbeddingStateStore _inner = new();
        private bool _raced;

        public ValueTask<MemoryEmbeddingState?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
            => _inner.GetAsync(tenantId, cancellationToken);

        public ValueTask UpsertAsync(MemoryEmbeddingState state, CancellationToken cancellationToken = default)
            => _inner.UpsertAsync(state, cancellationToken);

        public async ValueTask<bool> TryReplaceAsync(MemoryEmbeddingState state, DateTimeOffset? expectedUpdatedAt, CancellationToken cancellationToken = default)
        {
            if (!_raced)
            {
                _raced = true;
                await _inner.UpsertAsync(
                    new MemoryEmbeddingState(state.TenantId, new MemoryEmbeddingProfile("other-instance", null, 4, 3), null, DateTimeOffset.UtcNow.AddSeconds(1)),
                    cancellationToken);
            }

            return await _inner.TryReplaceAsync(state, expectedUpdatedAt, cancellationToken);
        }

        public ValueTask<MemoryEmbeddingState?> ClaimRunAsync(DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
            => _inner.ClaimRunAsync(now, leaseUntil, cancellationToken);

        public ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithRunsAsync(IReadOnlyCollection<MemoryReindexState> states, CancellationToken cancellationToken = default)
            => _inner.ListWithRunsAsync(states, cancellationToken);

        public ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithPendingPurgesAsync(CancellationToken cancellationToken = default)
            => _inner.ListWithPendingPurgesAsync(cancellationToken);
    }
}
