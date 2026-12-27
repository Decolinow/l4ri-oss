using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract every <see cref="IRunCheckpointStore"/> adapter must
/// satisfy, independent of backing storage. Subclass and implement
/// <see cref="CreateStoreAsync"/>; every <c>[Fact]</c> here then runs against
/// that adapter for free. Return <c>null</c> from <see cref="CreateStoreAsync"/>
/// when the adapter's backing infrastructure isn't reachable — tests skip
/// rather than fail, matching the rest of the integration suite.
/// </summary>
public abstract class RunCheckpointStoreContractTests : IAsyncLifetime
{
    private IRunCheckpointStore? _store;

    protected abstract Task<IRunCheckpointStore?> CreateStoreAsync();

    /// <summary>Override to release adapter-specific resources (connections, temp databases) after each test.</summary>
    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_ForATenant_ReturnsNothingOfAnotherTenant()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(new AgentRunCheckpoint(runId, AgentRunState.Running, 1, DateTimeOffset.UtcNow) { TenantId = "tenant-a" }, ct);

        Assert.Equal("tenant-a", (await store.GetAsync("tenant-a", runId, ct))?.TenantId);
        Assert.Null(await store.GetAsync("tenant-b", runId, ct));
    }

    [Fact]
    public async Task GetAsync_ForATenant_ReturnsNoUnassignedCheckpoint()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(new AgentRunCheckpoint(runId, AgentRunState.Running, 1, DateTimeOffset.UtcNow), ct);

        Assert.Null(await store.GetAsync("tenant-a", runId, ct));
        Assert.Null(await store.GetAsync("", runId, ct));
        Assert.NotNull(await store.GetAsync(runId, ct));
    }

    [Fact]
    public async Task GetAsync_WhenNoCheckpointExists_ReturnsNull()
    {
        var store = RequireStore();

        var checkpoint = await store.GetAsync(AgentRunId.Create(), TestContext.Current.CancellationToken);

        Assert.Null(checkpoint);
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsTheCheckpoint()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        var checkpoint = new AgentRunCheckpoint(runId, AgentRunState.Running, LastSequence: 3, DateTimeOffset.UtcNow)
        {
            LastEventType = AgentRunEventType.OutputDeltaProduced,
            LastMessage = "delta"
        };

        await store.UpsertAsync(checkpoint, TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(runId, loaded!.RunId);
        Assert.Equal(AgentRunState.Running, loaded.State);
        Assert.Equal(3, loaded.LastSequence);
        Assert.Equal(AgentRunEventType.OutputDeltaProduced, loaded.LastEventType);
    }

    [Fact]
    public async Task UpsertAsync_CalledAgainForSameRun_ReplacesThePreviousCheckpoint()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.UpsertAsync(
            new AgentRunCheckpoint(runId, AgentRunState.Running, LastSequence: 1, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        await store.UpsertAsync(
            new AgentRunCheckpoint(runId, AgentRunState.Completed, LastSequence: 9, DateTimeOffset.UtcNow)
            {
                LastEventType = AgentRunEventType.RunCompleted
            },
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(AgentRunState.Completed, loaded!.State);
        Assert.Equal(9, loaded.LastSequence);
    }

    [Fact]
    public async Task UpsertAsync_ForDifferentRuns_DoesNotCrossContaminate()
    {
        var store = RequireStore();
        var runA = AgentRunId.Create();
        var runB = AgentRunId.Create();

        await store.UpsertAsync(
            new AgentRunCheckpoint(runA, AgentRunState.Running, LastSequence: 1, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new AgentRunCheckpoint(runB, AgentRunState.Completed, LastSequence: 5, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        var loadedA = await store.GetAsync(runA, TestContext.Current.CancellationToken);
        var loadedB = await store.GetAsync(runB, TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Running, loadedA!.State);
        Assert.Equal(AgentRunState.Completed, loadedB!.State);
    }

    private static AgentRunCheckpoint Fenced(AgentRunId runId, long sequence, long token, AgentRunState state = AgentRunState.Running)
        => new(runId, state, sequence, DateTimeOffset.UtcNow) { FencingToken = token, LastMessage = $"seq {sequence}" };

    [Fact]
    public async Task TryUpsertAsync_WithTheFirstWriteOfARun_IsAcceptedAndStoresTheToken()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();

        Assert.True(await store.TryUpsertAsync(Fenced(runId, 1, token: 3), TestContext.Current.CancellationToken));

        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);
        Assert.Equal(3, loaded!.FencingToken);
        Assert.Equal(1, loaded.LastSequence);
    }

    [Fact]
    public async Task TryUpsertAsync_WithALowerToken_IsRefusedAndChangesNothing()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryUpsertAsync(Fenced(runId, 5, token: 4), TestContext.Current.CancellationToken);

        var accepted = await store.TryUpsertAsync(Fenced(runId, 9, token: 3, AgentRunState.Failed), TestContext.Current.CancellationToken);

        Assert.False(accepted);
        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);
        Assert.Equal(5, loaded!.LastSequence);
        Assert.Equal(AgentRunState.Running, loaded.State);
        Assert.Equal("seq 5", loaded.LastMessage);
        Assert.Equal(4, loaded.FencingToken);
    }

    [Fact]
    public async Task TryUpsertAsync_WithTheSameOrAHigherToken_IsAcceptedAndRaisesTheStoredToken()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryUpsertAsync(Fenced(runId, 1, token: 2), TestContext.Current.CancellationToken);

        Assert.True(await store.TryUpsertAsync(Fenced(runId, 2, token: 2), TestContext.Current.CancellationToken));
        Assert.True(await store.TryUpsertAsync(Fenced(runId, 3, token: 6), TestContext.Current.CancellationToken));

        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);
        Assert.Equal(3, loaded!.LastSequence);
        Assert.Equal(6, loaded.FencingToken);
        // The previous holder (token 2) is shut out from here on.
        Assert.False(await store.TryUpsertAsync(Fenced(runId, 4, token: 2), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryUpsertAsync_WithoutAToken_IsNeverRefusedAndKeepsTheStoredToken()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryUpsertAsync(Fenced(runId, 1, token: 8), TestContext.Current.CancellationToken);

        Assert.True(await store.TryUpsertAsync(Fenced(runId, 2, token: 0), TestContext.Current.CancellationToken));

        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);
        Assert.Equal(2, loaded!.LastSequence);
        Assert.Equal(8, loaded.FencingToken);
    }

    [Fact]
    public async Task UpsertAsync_WithAStaleToken_DropsTheWrite()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.UpsertAsync(Fenced(runId, 5, token: 4), TestContext.Current.CancellationToken);

        await store.UpsertAsync(Fenced(runId, 9, token: 1), TestContext.Current.CancellationToken);

        Assert.Equal(5, (await store.GetAsync(runId, TestContext.Current.CancellationToken))!.LastSequence);
    }

    [Fact]
    public async Task TryUpsertAsync_WithTwoWritersInParallel_NeverLetsTheLowerTokenWinTheLastWrite()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryUpsertAsync(Fenced(runId, 0, token: 1), TestContext.Current.CancellationToken);

        var old = Task.Run(async () =>
        {
            for (var i = 1; i <= 40; i++)
            {
                await store.TryUpsertAsync(Fenced(runId, 1000 + i, token: 1), TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);
        var current = Task.Run(async () =>
        {
            for (var i = 1; i <= 40; i++)
            {
                await store.TryUpsertAsync(Fenced(runId, 2000 + i, token: 2), TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);
        await Task.WhenAll(old, current);

        var loaded = await store.GetAsync(runId, TestContext.Current.CancellationToken);
        Assert.Equal(2, loaded!.FencingToken);
        Assert.Equal(2040, loaded.LastSequence);
    }

    private IRunCheckpointStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
