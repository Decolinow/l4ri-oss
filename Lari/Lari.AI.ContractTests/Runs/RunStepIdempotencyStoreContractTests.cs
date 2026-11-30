using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract every <see cref="IRunStepIdempotencyStore"/> adapter
/// must satisfy, independent of backing storage. See
/// <see cref="RunCheckpointStoreContractTests"/> for the subclassing pattern.
/// </summary>
public abstract class RunStepIdempotencyStoreContractTests : IAsyncLifetime
{
    private IRunStepIdempotencyStore? _store;

    protected abstract Task<IRunStepIdempotencyStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task TryBeginAsync_FirstCallForStep_Succeeds()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();

        var began = await store.TryBeginAsync(runId, "tool_call", "step-1", TestContext.Current.CancellationToken);

        Assert.True(began);
    }

    [Fact]
    public async Task TryBeginAsync_CalledTwiceForSameStep_SecondCallReturnsFalse()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryBeginAsync(runId, "tool_call", "step-1", TestContext.Current.CancellationToken);

        var beganAgain = await store.TryBeginAsync(runId, "tool_call", "step-1", TestContext.Current.CancellationToken);

        Assert.False(beganAgain);
    }

    [Fact]
    public async Task TryBeginAsync_CalledConcurrentlyByMultipleNodesForSameStep_OnlyOneWins()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => store.TryBeginAsync(runId, "tool_call", "step-race", TestContext.Current.CancellationToken).AsTask()));

        Assert.Single(results, started => started);
    }

    [Fact]
    public async Task CompleteAsync_ThenGetAsync_ReturnsTheCachedResult()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryBeginAsync(runId, "tool_call", "step-1", TestContext.Current.CancellationToken);

        await store.CompleteAsync(runId, "tool_call", "step-1", "the-response", isError: false, TestContext.Current.CancellationToken);
        var record = await store.GetAsync(runId, "tool_call", "step-1", TestContext.Current.CancellationToken);

        Assert.NotNull(record);
        Assert.True(record!.Completed);
        Assert.False(record.IsError);
        Assert.Equal("the-response", record.Response);
    }

    [Fact]
    public async Task TryBeginAsync_ForDifferentSteps_DoesNotConflict()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();

        var begunFirst = await store.TryBeginAsync(runId, "tool_call", "step-1", TestContext.Current.CancellationToken);
        var begunSecond = await store.TryBeginAsync(runId, "tool_call", "step-2", TestContext.Current.CancellationToken);

        Assert.True(begunFirst);
        Assert.True(begunSecond);
    }

    [Fact]
    public async Task GetAsync_WhenStepNeverBegan_ReturnsNull()
    {
        var store = RequireStore();

        var record = await store.GetAsync(AgentRunId.Create(), "tool_call", "never-started", TestContext.Current.CancellationToken);

        Assert.Null(record);
    }

    /// <summary>
    /// The begin lease the stores under test are created with. Short, so the tests that wait for it to pass stay fast;
    /// production stores default to five minutes.
    /// </summary>
    protected static readonly TimeSpan TestBeginLease = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task TryBeginAsync_AfterTheBeginLeaseExpired_SucceedsAgain()
    {
        // A process that died inside the tool left a begun step with no owner: after the lease another node may take it.
        var store = RequireStore();
        var runId = AgentRunId.Create();
        Assert.True(await store.TryBeginAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken));

        await Task.Delay(TestBeginLease * 2, TestContext.Current.CancellationToken);
        var beganAgain = await store.TryBeginAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken);

        Assert.True(beganAgain);
    }

    [Fact]
    public async Task TryBeginAsync_WithinTheBeginLease_StillReturnsFalse()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryBeginAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken);

        var beganAgain = await store.TryBeginAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken);

        Assert.False(beganAgain);
    }

    [Fact]
    public async Task TryBeginAsync_ForACompletedStep_NeverSucceedsAgain()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryBeginAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken);
        await store.CompleteAsync(runId, "tool_call", "step-lease", "done", isError: false, TestContext.Current.CancellationToken);

        await Task.Delay(TestBeginLease * 2, TestContext.Current.CancellationToken);
        var beganAgain = await store.TryBeginAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken);

        Assert.False(beganAgain);
        Assert.True((await store.GetAsync(runId, "tool_call", "step-lease", TestContext.Current.CancellationToken))!.Completed);
    }

    [Fact]
    public async Task RemoveExpiredAsync_DeletesCompletedRowsOlderThanTheCutoff_AndKeepsOpenOnes()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.TryBeginAsync(runId, "tool_call", "completed", TestContext.Current.CancellationToken);
        await store.CompleteAsync(runId, "tool_call", "completed", "done", isError: false, TestContext.Current.CancellationToken);
        await store.TryBeginAsync(runId, "tool_call", "open", TestContext.Current.CancellationToken);

        // A cutoff in the past removes nothing: the completed row is newer than it.
        var removedNothing = await store.RemoveExpiredAsync(DateTimeOffset.UtcNow.AddHours(-1), TestContext.Current.CancellationToken);
        Assert.NotNull(await store.GetAsync(runId, "tool_call", "completed", TestContext.Current.CancellationToken));

        var removed = await store.RemoveExpiredAsync(DateTimeOffset.UtcNow.AddMinutes(1), TestContext.Current.CancellationToken);

        Assert.True(removed >= 1);
        Assert.True(removedNothing >= 0);
        Assert.Null(await store.GetAsync(runId, "tool_call", "completed", TestContext.Current.CancellationToken));
        var open = await store.GetAsync(runId, "tool_call", "open", TestContext.Current.CancellationToken);
        Assert.NotNull(open);
        Assert.False(open!.Completed);
    }

    [Fact]
    public async Task CompleteAsync_WhenStepNeverBegan_DoesNotCreateARecord()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();

        await store.CompleteAsync(runId, "tool-call", "k", "r", isError: false, TestContext.Current.CancellationToken);

        Assert.Null(await store.GetAsync(runId, "tool-call", "k", TestContext.Current.CancellationToken));
        Assert.True(await store.TryBeginAsync(runId, "tool-call", "k", TestContext.Current.CancellationToken));
    }

    private IRunStepIdempotencyStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
