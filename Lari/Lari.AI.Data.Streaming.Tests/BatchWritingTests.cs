using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Data.Streaming.Tests;

/// <summary>
/// Events that arrive together are written together: the router hands a batch sink its events in one call, and the durable-history
/// sink joins consecutive answer-text chunks of a run before it appends the batch to the event store in one write.
/// </summary>
public sealed class BatchWritingTests
{
    private static readonly AgentRunId RunA = AgentRunId.Create();
    private static readonly AgentRunId RunB = AgentRunId.Create();

    private static AgentRunEvent Event(AgentRunId run, long sequence, AgentRunEventType type, string text = "")
        => new(type, text, DateTimeOffset.UtcNow.AddMilliseconds(sequence))
        {
            RunId = run,
            Sequence = sequence,
            TenantId = "tenant",
            AgentName = "agent",
            SessionId = "session",
            Data = type is AgentRunEventType.OutputDeltaProduced or AgentRunEventType.ReasoningDeltaProduced ? text : null
        };

    private sealed class RecordingStore : IAgentRunEventStore
    {
        public List<IReadOnlyList<AgentRunEvent>> Batches { get; } = [];

        public int SingleAppends { get; private set; }

        public ValueTask AppendAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            SingleAppends++;
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AgentRunEvent> runEvents, CancellationToken cancellationToken = default)
        {
            Batches.Add(runEvents);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(AgentRunId rootRunId, long afterSequence = 0, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);

        public ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(string sessionId, int limit = 5000, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);
    }

    [Fact]
    public async Task TheDurableHistorySink_JoinsConsecutiveTextChunksOfARunAndWritesTheBatchOnce()
    {
        var store = new RecordingStore();
        var sink = new PersistentAgentRunEventSink(store);

        await sink.WriteBatchAsync(
            [
                Event(RunA, 1, AgentRunEventType.RunStarted),
                Event(RunA, 2, AgentRunEventType.OutputDeltaProduced, "Hel"),
                Event(RunB, 1, AgentRunEventType.OutputDeltaProduced, "other"),
                Event(RunA, 3, AgentRunEventType.OutputDeltaProduced, "lo "),
                Event(RunA, 4, AgentRunEventType.OutputDeltaProduced, "world"),
                Event(RunA, 5, AgentRunEventType.ToolCallStarted),
                Event(RunA, 6, AgentRunEventType.OutputDeltaProduced, "!"),
                Event(RunA, 7, AgentRunEventType.OutputDeltaProduced, "?")
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(0, store.SingleAppends);
        var written = Assert.Single(store.Batches);
        Assert.Equal([1L, 4L, 1L, 5L, 7L], written.Select(e => e.Sequence));
        Assert.Equal(["", "Hello world", "other", "", "!?"], written.Select(e => e.Message));
        var joined = written.Single(e => e.Sequence == 4);
        Assert.Equal("Hello world", joined.Data);
        Assert.Equal(RunA, joined.RunId);
    }

    [Fact]
    public async Task TheDurableHistorySink_KeepsReasoningAndAnswerTextApartAndChunksOfOtherSourcesApart()
    {
        var store = new RecordingStore();
        var sink = new PersistentAgentRunEventSink(store);
        var child = AgentRunId.Create();

        await sink.WriteBatchAsync(
            [
                Event(RunA, 1, AgentRunEventType.ReasoningDeltaProduced, "think"),
                Event(RunA, 2, AgentRunEventType.OutputDeltaProduced, "a"),
                Event(RunA, 3, AgentRunEventType.OutputDeltaProduced, "b") with { SourceRunId = child },
                Event(RunA, 4, AgentRunEventType.OutputDeltaProduced, "c") with { SourceRunId = child }
            ],
            TestContext.Current.CancellationToken);

        var written = Assert.Single(store.Batches);
        Assert.Equal(["think", "a", "bc"], written.Select(e => e.Message));
    }

    [Fact]
    public async Task TheDurableHistorySink_WithNothingToJoin_PassesTheBatchOn()
    {
        var store = new RecordingStore();
        var sink = new PersistentAgentRunEventSink(store);
        var events = new[] { Event(RunA, 1, AgentRunEventType.RunStarted), Event(RunA, 2, AgentRunEventType.RunCompleted) };

        await sink.WriteBatchAsync(events, TestContext.Current.CancellationToken);

        Assert.Equal(events.Select(e => e.EventId), Assert.Single(store.Batches).Select(e => e.EventId));
    }

    private sealed class BatchSink(string name) : IBatchLariEventSink
    {
        public string Name { get; } = name;
        public List<IReadOnlyList<AgentRunEvent>> Batches { get; } = [];
        public List<AgentRunEvent> Singles { get; } = [];

        public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            Singles.Add(@event);
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteBatchAsync(IReadOnlyList<AgentRunEvent> events, CancellationToken ct = default)
        {
            Batches.Add(events);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlainSink(string name) : ILariEventSink
    {
        public string Name { get; } = name;
        public List<AgentRunEvent> Events { get; } = [];

        public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            Events.Add(@event);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TheRouter_GivesABatchSinkItsAcceptedEventsInOneCallAndOtherSinksOneByOne()
    {
        var batchSink = new BatchSink("history");
        var plainSink = new PlainSink("audit");
        var options = new StreamingOptions();
        options.Routes.Add(new SinkRouteOptions { SinkName = "history" });
        options.Routes.Add(new SinkRouteOptions { SinkName = "audit", IncludedEventTypes = [AgentRunEventType.RunCompleted.ToString()] });
        var router = new DefaultEventRouter([batchSink, plainSink], Options.Create(options));
        var events = new[]
        {
            Event(RunA, 1, AgentRunEventType.RunStarted),
            Event(RunA, 2, AgentRunEventType.OutputDeltaProduced, "x"),
            Event(RunA, 3, AgentRunEventType.RunCompleted)
        };

        await router.RouteEventsAsync(events, TestContext.Current.CancellationToken);

        Assert.Equal(events.Select(e => e.EventId), Assert.Single(batchSink.Batches).Select(e => e.EventId));
        Assert.Empty(batchSink.Singles);
        Assert.Equal([events[2].EventId], plainSink.Events.Select(e => e.EventId));
    }

    [Fact]
    public async Task TheRouter_RoutesASingleEventOfABatchLikeRouteEventAsync()
    {
        var batchSink = new BatchSink("history");
        var options = new StreamingOptions();
        options.Routes.Add(new SinkRouteOptions { SinkName = "history" });
        var router = new DefaultEventRouter([batchSink], Options.Create(options));

        await router.RouteEventsAsync([Event(RunA, 1, AgentRunEventType.RunStarted)], TestContext.Current.CancellationToken);

        Assert.Single(batchSink.Singles);
        Assert.Empty(batchSink.Batches);
    }
}
