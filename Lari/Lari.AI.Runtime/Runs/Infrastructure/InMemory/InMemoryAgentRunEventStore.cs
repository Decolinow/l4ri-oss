using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>
/// Process-local IAgentRunEventStore, for local development and tests.
/// Unlike InMemoryRunEventBus (the live/tail transport, short retention
/// after a run completes), this is meant to behave like the durable
/// implementations (Mongo/Postgres) within a single process: it keeps
/// everything until MaxRetainedRuns is hit, then evicts the oldest
/// *runs* (not individual events) to bound memory, matching
/// InMemoryRunStore.MaxRetainedSteps's existing cap pattern.
/// </summary>
public sealed class InMemoryAgentRunEventStore : IAgentRunEventStore
{
    internal const int MaxRetainedRuns = 5_000;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, List<AgentRunEvent>> _eventsByRootRun = [];
    private readonly Dictionary<string, HashSet<Guid>> _rootRunsBySession = [];
    private readonly Queue<Guid> _rootRunInsertionOrder = new();
    private readonly HashSet<Guid> _eventIds = [];

    // Every run id ever seen (root or nested) maps to its own root run id.
    // Lets GetByRunAsync accept either a root run id or a nested delegated
    // run's own id and find
    // the same full, root-scoped history either way.
    private readonly Dictionary<Guid, Guid> _rootRunIdByAnyRunId = [];

    /// <inheritdoc />
    public ValueTask AppendAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rootRunId = (runEvent.RootRunId ?? runEvent.RunId).Value;

        lock (_gate)
        {
            if (!_eventIds.Add(runEvent.EventId))
            {
                return ValueTask.CompletedTask;
            }

            if (!_eventsByRootRun.TryGetValue(rootRunId, out var events))
            {
                events = [];
                _eventsByRootRun[rootRunId] = events;
                _rootRunInsertionOrder.Enqueue(rootRunId);
                EvictOldestRunsIfNeeded();
            }

            events.Add(runEvent);
            _rootRunIdByAnyRunId[runEvent.RunId.Value] = rootRunId;
            if (runEvent.SourceRunId is { } sourceRunId)
            {
                _rootRunIdByAnyRunId[sourceRunId.Value] = rootRunId;
            }

            if (!string.IsNullOrWhiteSpace(runEvent.SessionId))
            {
                if (!_rootRunsBySession.TryGetValue(runEvent.SessionId, out var runs))
                {
                    runs = [];
                    _rootRunsBySession[runEvent.SessionId] = runs;
                }
                runs.Add(rootRunId);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask AppendBatchAsync(IReadOnlyList<AgentRunEvent> runEvents, CancellationToken cancellationToken = default)
    {
        foreach (var runEvent in runEvents)
        {
            await AppendAsync(runEvent, cancellationToken);
        }
    }

    /// <inheritdoc />
    public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_rootRunIdByAnyRunId.TryGetValue(runId.Value, out var rootRunId)
                || !_eventsByRootRun.TryGetValue(rootRunId, out var events))
            {
                return ValueTask.FromResult(0L);
            }

            var last = 0L;
            foreach (var runEvent in events)
            {
                if (runEvent.RunId == runId && runEvent.Sequence > last)
                {
                    last = runEvent.Sequence;
                }
            }

            return ValueTask.FromResult(last);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        AgentRunId rootRunId,
        long afterSequence = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var effectiveRoot = _rootRunIdByAnyRunId.GetValueOrDefault(rootRunId.Value, rootRunId.Value);
            if (!_eventsByRootRun.TryGetValue(effectiveRoot, out var events))
            {
                return ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);
            }

            IReadOnlyList<AgentRunEvent> result = events
                .Where(evt => evt.RunId.Value == effectiveRoot && evt.Sequence > afterSequence)
                .OrderBy(evt => evt.Sequence)
                .ToArray();
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionNewestAsync(
        string sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (limit <= 0 || !_rootRunsBySession.TryGetValue(sessionId, out var rootRunIds))
            {
                return ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);
            }

            IReadOnlyList<AgentRunEvent> result = rootRunIds
                .Where(_eventsByRootRun.ContainsKey)
                .SelectMany(id => _eventsByRootRun[id].Where(evt => evt.RunId.Value == id))
                .OrderByDescending(evt => evt.Timestamp)
                .ThenByDescending(evt => evt.Sequence)
                .Take(limit)
                .Reverse()
                .ToArray();
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string sessionId,
        int limit = 5_000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_rootRunsBySession.TryGetValue(sessionId, out var rootRunIds))
            {
                return ValueTask.FromResult<IReadOnlyList<AgentRunEvent>>([]);
            }

            // Root-scoped only (RunId == the root it's filed under) -- see
            // MongoAgentRunEventStore.OnlyRootScoped's doc comment for why
            // mixing in a nested run's own natively-sequenced entries would
            // interleave causally-unrelated Sequence numbering.
            IReadOnlyList<AgentRunEvent> result = rootRunIds
                .Where(_eventsByRootRun.ContainsKey)
                .SelectMany(id => _eventsByRootRun[id].Where(evt => evt.RunId.Value == id))
                .OrderBy(evt => evt.Timestamp)
                .ThenBy(evt => evt.Sequence)
                .Take(limit)
                .ToArray();
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var removed = 0;
            foreach (var runId in runIds)
            {
                if (_eventsByRootRun.TryGetValue(runId.Value, out var events)
                    && events.Any(evt => string.Equals(evt.TenantId, tenantId, StringComparison.Ordinal)))
                {
                    removed += RemoveRootRun(runId.Value, events);
                }
            }

            return ValueTask.FromResult(removed);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_rootRunsBySession.TryGetValue(sessionId, out var rootRunIds))
            {
                return ValueTask.FromResult(0);
            }

            var removed = 0;
            var kept = new HashSet<Guid>();
            foreach (var rootRunId in rootRunIds)
            {
                if (!_eventsByRootRun.TryGetValue(rootRunId, out var events))
                {
                    continue;
                }

                if (!events.Any(evt => string.Equals(evt.TenantId, tenantId, StringComparison.Ordinal)))
                {
                    kept.Add(rootRunId);
                    continue;
                }

                removed += RemoveRootRun(rootRunId, events);
            }

            if (kept.Count == 0)
            {
                _rootRunsBySession.Remove(sessionId);
            }
            else
            {
                _rootRunsBySession[sessionId] = kept;
            }

            return ValueTask.FromResult(removed);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteOlderThanAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var removed = 0;
            foreach (var (rootRunId, events) in _eventsByRootRun.ToArray())
            {
                if (removed >= batchSize)
                {
                    break;
                }

                // A root run's history is removed whole, once its newest event is older than the cutoff.
                if (events.Count > 0 && events.Max(evt => evt.Timestamp) < cutoff)
                {
                    removed += RemoveRootRun(rootRunId, events);
                }
            }

            return ValueTask.FromResult(removed);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteOlderThanAsync(string tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var removed = 0;
            foreach (var (rootRunId, events) in _eventsByRootRun.ToArray())
            {
                if (removed >= batchSize)
                {
                    break;
                }

                if (events.Count > 0 && events.All(evt => evt.TenantId == tenantId) && events.Max(evt => evt.Timestamp) < cutoff)
                {
                    removed += RemoveRootRun(rootRunId, events);
                }
            }

            return ValueTask.FromResult(removed);
        }
    }

    /// <summary>Must be called under _gate. Forgets one root run and its events.</summary>
    private int RemoveRootRun(Guid rootRunId, List<AgentRunEvent> events)
    {
        _eventsByRootRun.Remove(rootRunId);
        foreach (var runEvent in events)
        {
            _eventIds.Remove(runEvent.EventId);
        }

        foreach (var key in _rootRunIdByAnyRunId.Where(pair => pair.Value == rootRunId).Select(pair => pair.Key).ToArray())
        {
            _rootRunIdByAnyRunId.Remove(key);
        }

        foreach (var runs in _rootRunsBySession.Values)
        {
            runs.Remove(rootRunId);
        }

        return events.Count;
    }

    /// <summary>Must be called under _gate. Evicts the oldest root run's full event history.</summary>
    private void EvictOldestRunsIfNeeded()
    {
        while (_rootRunInsertionOrder.Count > MaxRetainedRuns && _rootRunInsertionOrder.TryDequeue(out var oldest))
        {
            if (_eventsByRootRun.Remove(oldest, out var events))
            {
                foreach (var @event in events)
                {
                    _eventIds.Remove(@event.EventId);
                }
            }
            foreach (var runs in _rootRunsBySession.Values)
            {
                runs.Remove(oldest);
            }
        }
    }
}
