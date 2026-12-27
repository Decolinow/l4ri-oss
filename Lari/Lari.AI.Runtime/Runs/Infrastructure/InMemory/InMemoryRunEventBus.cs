using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>A run event bus and feed that keep events in memory, for a single process.</summary>
public sealed class InMemoryRunEventBus : IRunEventBus, IRunEventFeed
{
    private static readonly TimeSpan DefaultCompletedRunRetention = TimeSpan.FromMinutes(10);

    /// <summary>How many events a subscriber of one run may have waiting; past it the subscription ends with <see cref="RunEventSubscriberFellBehindException"/>.</summary>
    public const int DefaultSubscriberCapacity = 10_000;

    private readonly int _subscriberCapacity;

    private readonly TimeSpan _completedRunRetention;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, List<AgentRunEvent>> _eventsByRun = [];

    // The highest fencing token accepted for each run (see RunFencing). Dropped with the run's events.
    private readonly Dictionary<Guid, long> _fencingTokens = [];

    // Oldest-first queue of (runId, completedAt) for runs that reached a terminal event. Lets
    // eviction find expired history in O(expired count) instead of scanning every run on every
    // publish — without this, a long-lived process accumulates one event list per run forever
    // (the original bug: a plain List<AgentRunEvent> across all runs, never trimmed).
    private readonly Queue<(Guid RunId, DateTimeOffset CompletedAt)> _completedRuns = new();

    private readonly ConcurrentDictionary<
        Guid,
        ConcurrentDictionary<Guid, Channel<AgentRunEvent>>> _subscribers = new();

    /// <summary>Creates an empty bus.</summary>
    public InMemoryRunEventBus()
        : this(DefaultCompletedRunRetention)
    {
    }

    /// <summary>
    /// <paramref name="completedRunRetention"/> is injectable (default unchanged) purely so
    /// tests can exercise eviction without waiting on the real default.
    /// </summary>
    public InMemoryRunEventBus(TimeSpan completedRunRetention)
        : this(completedRunRetention, DefaultSubscriberCapacity)
    {
    }

    /// <summary>
    /// <paramref name="subscriberCapacity"/> bounds the events a subscriber of one run may leave unread; the all-runs feed is never bounded,
    /// because the durable history and the sinks read it and must not lose an event.
    /// </summary>
    public InMemoryRunEventBus(TimeSpan completedRunRetention, int subscriberCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(subscriberCapacity, 1);
        _completedRunRetention = completedRunRetention;
        _subscriberCapacity = subscriberCapacity;
    }

    /// <inheritdoc />
    public int PartitionCount => 1;

    /// <inheritdoc />
    public bool IsShared => false;

    /// <summary>
    /// The one partition of a process-local bus: every event of every run, in publish order, read from the start of the retained
    /// history like the all-runs subscription. Acknowledging is a no-op (a process-local bus has nothing to redeliver).
    /// </summary>
    public async IAsyncEnumerable<RunEventDelivery> ConsumePartitionAsync(
        int partition,
        string consumer,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(partition, 0);
        await foreach (var runEvent in SubscribeAsync(AgentRunId.Empty, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            yield return new RunEventDelivery(runEvent, static () => ValueTask.CompletedTask);
        }
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(
        AgentRunEvent runEvent,
        CancellationToken cancellationToken = default)
        => await TryPublishAsync(runEvent, RunFencing.Unfenced, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public ValueTask<bool> TryFenceAsync(AgentRunId runId, long fencingToken, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (RunFencing.IsStale(StoredToken(runId.Value), fencingToken))
            {
                return ValueTask.FromResult(false);
            }

            RaiseToken(runId.Value, fencingToken);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryPublishAsync(
        AgentRunEvent runEvent,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (RunFencing.IsStale(StoredToken(runEvent.RunId.Value), fencingToken))
            {
                return ValueTask.FromResult(false);
            }

            RaiseToken(runEvent.RunId.Value, fencingToken);
            if (!_eventsByRun.TryGetValue(runEvent.RunId.Value, out var events))
            {
                events = [];
                _eventsByRun[runEvent.RunId.Value] = events;
            }

            events.Add(runEvent);

            if (IsTerminal(runEvent.Type))
            {
                _completedRuns.Enqueue((runEvent.RunId.Value, DateTimeOffset.UtcNow));
            }

            EvictExpiredCompletedRuns();
        }

        PublishToSubscribers(runEvent.RunId.Value, runEvent);
        PublishToSubscribers(Guid.Empty, runEvent);
        return ValueTask.FromResult(true);
    }

    private long StoredToken(Guid runId) => _fencingTokens.TryGetValue(runId, out var token) ? token : 0;

    private void RaiseToken(Guid runId, long fencingToken)
    {
        if (fencingToken != RunFencing.Unfenced)
        {
            _fencingTokens[runId] = RunFencing.Advance(StoredToken(runId), fencingToken);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId,
        long? afterSequence = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        var subscriberId = Guid.NewGuid();
        var channel = runId.Value == Guid.Empty
            ? Channel.CreateUnbounded<AgentRunEvent>(
                new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                })
            : Channel.CreateBounded<AgentRunEvent>(
                new BoundedChannelOptions(_subscriberCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait
                });
        var subscribersForRun = _subscribers.GetOrAdd(
            runId.Value,
            _ => new ConcurrentDictionary<Guid, Channel<AgentRunEvent>>());
        subscribersForRun[subscriberId] = channel;

        try
        {
            var allRuns = runId.Value == Guid.Empty;
            AgentRunEvent[] replay;
            // Whether this specific run already reached a terminal event, regardless of
            // whether that event itself is after `afterSequence` (and therefore actually
            // included in `replay`). Only meaningful for a single-run subscription — the
            // Guid.Empty "all runs" broadcast feed has no terminal state of its own and must
            // never short-circuit this way.
            var runAlreadyTerminal = false;
            lock (_gate)
            {
                if (runId.Value == Guid.Empty)
                {
                    replay = _eventsByRun.Values.SelectMany(events => events)
                        // Sequences are scoped to a run, so a global feed must
                        // use the event timestamp as its primary ordering key.
                        .OrderBy(evt => evt.Timestamp)
                        .ThenBy(evt => evt.Sequence)
                        .ThenBy(evt => evt.EventId)
                        .ToArray();
                }
                else
                {
                    var events = _eventsByRun.TryGetValue(runId.Value, out var forRun) ? forRun : [];
                    runAlreadyTerminal = events.Any(evt => IsTerminal(evt.Type));
                    replay = events
                        .Where(evt => afterSequence is null || evt.Sequence > afterSequence.Value)
                        .OrderBy(evt => evt.Sequence)
                        .ToArray();
                }
            }

            var minimumSequence = afterSequence ?? 0;
            var seenEventIds = new HashSet<Guid>();
            foreach (var evt in replay)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seenEventIds.Add(evt.EventId)) continue;
                yield return evt;
                if (!allRuns && IsTerminal(evt.Type))
                {
                    yield break;
                }
            }

            // The run already finished before this subscription started, and its terminal
            // event's sequence is <= afterSequence (so it wasn't replayed above, e.g. a
            // caller resuming from exactly the run's last-seen/terminal sequence). No future
            // event will ever arrive for a finished run, so waiting on the live channel below
            // would hang forever — this is the fix for a real reconnect-after-completion
            // hang, not just a test artifact.
            if (runAlreadyTerminal)
            {
                yield break;
            }

            await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
            {
                if (!seenEventIds.Add(evt.EventId))
                {
                    continue;
                }

                // `afterSequence` describes what the caller already had at
                // subscription time. It must not become a moving high-water
                // mark: live delivery can observe sequence N before N-1.
                if (!allRuns && evt.Sequence <= minimumSequence)
                {
                    continue;
                }

                yield return evt;
                if (!allRuns && IsTerminal(evt.Type))
                {
                    yield break;
                }
            }
        }
        finally
        {
            subscribersForRun.TryRemove(subscriberId, out _);
            if (subscribersForRun.IsEmpty)
            {
                _subscribers.TryRemove(runId.Value, out _);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var last = 0L;
            if (_eventsByRun.TryGetValue(runId.Value, out var events))
            {
                foreach (var evt in events)
                {
                    if (evt.Sequence > last)
                    {
                        last = evt.Sequence;
                    }
                }
            }

            return ValueTask.FromResult(last);
        }
    }

    /// <summary>
    /// Drops event history for runs that reached a terminal state more than
    /// <see cref="_completedRunRetention"/> ago. Must be called under <see cref="_gate"/>.
    /// Bounds this store's memory for long-lived processes — history for a run that finished
    /// within the retention window is still available for reconnect/replay
    /// (<see cref="SubscribeAsync"/>), matching the "disconnect and resume event streaming"
    /// requirement; older completed runs are assumed to have no pending reconnects left.
    /// </summary>
    private void EvictExpiredCompletedRuns()
    {
        var cutoff = DateTimeOffset.UtcNow - _completedRunRetention;
        while (_completedRuns.Count > 0 && _completedRuns.Peek().CompletedAt < cutoff)
        {
            var (runId, _) = _completedRuns.Dequeue();
            _eventsByRun.Remove(runId);
            _fencingTokens.Remove(runId);
        }
    }

    private void PublishToSubscribers(Guid runId, AgentRunEvent runEvent)
    {
        if (!_subscribers.TryGetValue(runId, out var subscribers))
        {
            return;
        }

        foreach (var channel in subscribers.Values)
        {
            if (!channel.Writer.TryWrite(runEvent))
            {
                // A reader that stopped reading must not hold the run's events in memory without end: its subscription ends with an
                // error after what it already has, and it subscribes again from the last sequence it saw.
                channel.Writer.TryComplete(new RunEventSubscriberFellBehindException(new AgentRunId(runId), _subscriberCapacity));
            }
        }
    }

    private static bool IsTerminal(AgentRunEventType type)
        => type is AgentRunEventType.RunCompleted
            or AgentRunEventType.RunFailed
            or AgentRunEventType.RunCancelled
            or AgentRunEventType.BudgetExceeded
            or AgentRunEventType.ContextLimitExceeded;
}
