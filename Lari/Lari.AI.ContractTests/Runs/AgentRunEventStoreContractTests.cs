using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract every IAgentRunEventStore adapter must satisfy,
/// independent of backing storage. See
/// RunStepIdempotencyStoreContractTests for the subclassing pattern this
/// mirrors.
/// </summary>
public abstract class AgentRunEventStoreContractTests : IAsyncLifetime
{
    private IAgentRunEventStore? _store;

    protected abstract Task<IAgentRunEventStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static AgentRunEvent Event(
        AgentRunId runId,
        long sequence,
        AgentRunEventType type = AgentRunEventType.OutputDeltaProduced,
        AgentRunId? rootRunId = null,
        AgentRunId? sourceRunId = null,
        string? sessionId = null,
        string tenantId = "tenant-a",
        string message = "hello")
        => new(type, message, DateTimeOffset.UtcNow)
        {
            RunId = runId,
            RootRunId = rootRunId,
            SourceRunId = sourceRunId,
            SessionId = sessionId,
            TenantId = tenantId,
            Sequence = sequence
        };

    [Fact]
    public async Task AppendAsync_ThenGetByRunAsync_ReturnsItOrderedBySequence()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();

        await store.AppendAsync(Event(runId, 2, message: "second"), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(runId, 1, message: "first"), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(runId, 3, message: "third"), TestContext.Current.CancellationToken);

        var events = await store.GetByRunAsync(runId, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["first", "second", "third"], events.Select(e => e.Message));
    }

    [Fact]
    public async Task GetByRunAsync_WithAfterSequence_ExcludesEarlierEvents()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        await store.AppendAsync(Event(runId, 1), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(runId, 2), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(runId, 3), TestContext.Current.CancellationToken);

        var events = await store.GetByRunAsync(runId, afterSequence: 1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([2, 3], events.Select(e => e.Sequence));
    }

    [Fact]
    public async Task GetByRunAsync_ForUnknownRun_ReturnsEmpty()
    {
        var store = RequireStore();

        var events = await store.GetByRunAsync(AgentRunId.Create(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
    }

    [Fact]
    public async Task AppendAsync_ForDelegatedEvent_IsFiledUnderTheRootRun()
    {
        var store = RequireStore();
        var rootRunId = AgentRunId.Create();
        var childRunId = AgentRunId.Create();

        // A projected child event (spec section 3.1): RunId is the root's,
        // matching what InMemoryAgentRuntime.ExecuteDelegationAsync actually
        // publishes -- GetByRunAsync(rootRunId) must find it via RootRunId,
        // not RunId.
        var projected = Event(rootRunId, 5, rootRunId: rootRunId, sourceRunId: childRunId);
        await store.AppendAsync(projected, TestContext.Current.CancellationToken);

        var events = await store.GetByRunAsync(rootRunId, cancellationToken: TestContext.Current.CancellationToken);

        var found = Assert.Single(events);
        Assert.Equal(childRunId, found.SourceRunId);
    }

    [Fact]
    public async Task GetByRunAsync_CalledWithANestedDelegatedRunsOwnId_ReturnsTheSameRootScopedHistory()
    {
        var store = RequireStore();
        var rootRunId = AgentRunId.Create();
        var childRunId = AgentRunId.Create();

        // Matches what InMemoryAgentRuntime.ExecuteDelegationAsync actually
        // publishes: the child's own native event (RunId=childRunId,
        // RootRunId=rootRunId) alongside the projected copy on the root's
        // own stream (RunId=rootRunId, SourceRunId=childRunId). Only the
        // latter is "root-scoped" (RunId == RootRunId) -- the former uses
        // the child's own independent Sequence counter, so it must not be
        // mixed into a Sequence-ordered root history (see
        // MongoAgentRunEventStore.OnlyRootScoped's doc comment).
        await store.AppendAsync(
            Event(childRunId, 1, rootRunId: rootRunId, message: "child-native"),
            TestContext.Current.CancellationToken);
        await store.AppendAsync(
            Event(rootRunId, 2, rootRunId: rootRunId, sourceRunId: childRunId, message: "root-projected"),
            TestContext.Current.CancellationToken);

        var byRoot = await store.GetByRunAsync(rootRunId, cancellationToken: TestContext.Current.CancellationToken);
        var byChild = await store.GetByRunAsync(childRunId, cancellationToken: TestContext.Current.CancellationToken);

        var onlyRootScoped = Assert.Single(byRoot);
        Assert.Equal("root-projected", onlyRootScoped.Message);
        Assert.Equal(byRoot.Select(e => e.EventId), byChild.Select(e => e.EventId));
    }

    [Fact]
    public async Task GetBySessionAsync_ReturnsEventsFromEveryRunInTheSession_OrderedByTimestampThenSequence()
    {
        var store = RequireStore();
        var sessionId = Guid.NewGuid().ToString();
        var firstRunId = AgentRunId.Create();
        var secondRunId = AgentRunId.Create();

        await store.AppendAsync(
            Event(firstRunId, 1, sessionId: sessionId, message: "turn-1"),
            TestContext.Current.CancellationToken);
        await Task.Delay(5, TestContext.Current.CancellationToken);
        await store.AppendAsync(
            Event(secondRunId, 1, sessionId: sessionId, message: "turn-2"),
            TestContext.Current.CancellationToken);
        await store.AppendAsync(
            Event(AgentRunId.Create(), 1, sessionId: Guid.NewGuid().ToString(), message: "other-session"),
            TestContext.Current.CancellationToken);

        var events = await store.GetBySessionAsync(sessionId, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["turn-1", "turn-2"], events.Select(e => e.Message));
    }

    [Fact]
    public async Task GetBySessionAsync_ForUnknownSession_ReturnsEmpty()
    {
        var store = RequireStore();

        var events = await store.GetBySessionAsync(
            Guid.NewGuid().ToString(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
    }

    [Fact]
    public async Task GetBySessionAsync_RespectsLimit()
    {
        var store = RequireStore();
        var sessionId = Guid.NewGuid().ToString();
        var runId = AgentRunId.Create();
        for (var i = 1; i <= 5; i++)
        {
            await store.AppendAsync(Event(runId, i, sessionId: sessionId), TestContext.Current.CancellationToken);
        }

        var events = await store.GetBySessionAsync(sessionId, limit: 2, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task GetLastSequence_ReturnsTheHighestSequenceOfTheRun()
    {
        var store = RequireStore();
        var runId = AgentRunId.Create();
        var other = AgentRunId.Create();
        await store.AppendAsync(Event(runId, 3), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(runId, 41), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(runId, 7), TestContext.Current.CancellationToken);
        await store.AppendAsync(Event(other, 900), TestContext.Current.CancellationToken);

        Assert.Equal(41, await store.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken));
        Assert.Equal(900, await store.GetLastSequenceAsync(other, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetLastSequence_UnknownRun_ReturnsZero()
    {
        var store = RequireStore();

        Assert.Equal(0, await store.GetLastSequenceAsync(AgentRunId.Create(), TestContext.Current.CancellationToken));
    }

    private IAgentRunEventStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
