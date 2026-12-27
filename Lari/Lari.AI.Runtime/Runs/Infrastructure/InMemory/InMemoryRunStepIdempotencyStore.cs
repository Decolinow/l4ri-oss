using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>A step idempotency store that keeps steps in memory, for a single process.</summary>
public sealed class InMemoryRunStepIdempotencyStore : IRunStepIdempotencyStore
{
    /// <summary>
    /// How long a begun, uncompleted step keeps its owner. Longer than the longest tool call (60 seconds by default),
    /// or a slow tool would run twice.
    /// </summary>
    public static readonly TimeSpan DefaultBeginLease = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<(Guid RunId, string StepType, string StepKey), RunStepIdempotencyRecord> _records = new();
    private readonly TimeSpan _beginLease;

    /// <summary>
    /// Creates the store; <paramref name="beginLease"/> is how long a begun step is held before another may begin it.
    /// </summary>
    public InMemoryRunStepIdempotencyStore(TimeSpan? beginLease = null)
    {
        _beginLease = beginLease ?? DefaultBeginLease;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryBeginAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (runId.Value, stepType, stepKey);
        var now = DateTimeOffset.UtcNow;
        var record = new RunStepIdempotencyRecord(runId, stepType, stepKey, now);
        if (_records.TryAdd(key, record))
        {
            return ValueTask.FromResult(true);
        }

        // A begun step whose lease ran out has no owner (the process that began it died inside the tool), so it can be
        // taken over. A completed step never can. The swap fails when another caller changed the record first.
        return ValueTask.FromResult(
            _records.TryGetValue(key, out var existing)
            && !existing.Completed
            && existing.CreatedAt + _beginLease < now
            && _records.TryUpdate(key, record, existing));
    }

    /// <inheritdoc />
    public ValueTask CompleteAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        string response,
        bool isError,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (runId.Value, stepType, stepKey);

        // Completing a step that was never begun does nothing, like the MongoDB and PostgreSQL stores. The swap is retried
        // when another caller changed the record in between.
        while (_records.TryGetValue(key, out var existing))
        {
            var completedAt = DateTimeOffset.UtcNow;
            if (_records.TryUpdate(
                    key,
                    existing with { Completed = true, IsError = isError, Response = response, CompletedAt = completedAt },
                    existing))
            {
                break;
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removed = 0;
        foreach (var (key, record) in _records)
        {
            if (record.Completed
                && record.CompletedAt < completedBefore
                && _records.TryRemove(new KeyValuePair<(Guid RunId, string StepType, string StepKey), RunStepIdempotencyRecord>(key, record)))
            {
                removed++;
            }
        }

        return ValueTask.FromResult(removed);
    }

    /// <inheritdoc />
    public ValueTask<RunStepIdempotencyRecord?> GetAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (runId.Value, stepType, stepKey);
        return ValueTask.FromResult(
            _records.TryGetValue(key, out var record)
                ? record
                : null);
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = runIds.Select(runId => runId.Value).ToHashSet();
        var removed = 0;
        foreach (var key in _records.Keys.Where(key => ids.Contains(key.RunId)).ToArray())
        {
            if (_records.TryRemove(key, out _)) removed++;
        }

        return ValueTask.FromResult(removed);
    }
}

/// <summary>A step idempotency store that keeps nothing.</summary>
public sealed class NoOpRunStepIdempotencyStore : IRunStepIdempotencyStore
{
    /// <inheritdoc />
    public ValueTask<bool> TryBeginAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    /// <inheritdoc />
    public ValueTask CompleteAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        string response,
        bool isError,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <inheritdoc />
    public ValueTask<RunStepIdempotencyRecord?> GetAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<RunStepIdempotencyRecord?>(null);
}
