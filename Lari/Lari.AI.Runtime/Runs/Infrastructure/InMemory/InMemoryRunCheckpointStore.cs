using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>
/// Process-local <see cref="IRunCheckpointStore"/> that implements run fencing: a checkpoint whose
/// <see cref="AgentRunCheckpoint.FencingToken"/> is lower than the stored one is refused (see <see cref="RunFencing"/>).
/// </summary>
public sealed class InMemoryRunCheckpointStore : IRunCheckpointStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, AgentRunCheckpoint> _checkpoints = new();

    /// <inheritdoc />
    public async ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        => await TryUpsertAsync(checkpoint, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public ValueTask<bool> TryUpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var stored = _checkpoints.TryGetValue(checkpoint.RunId.Value, out var existing) ? existing.FencingToken : 0;
            if (RunFencing.IsStale(stored, checkpoint.FencingToken))
            {
                return ValueTask.FromResult(false);
            }

            _checkpoints[checkpoint.RunId.Value] = checkpoint with
            {
                FencingToken = RunFencing.Advance(stored, checkpoint.FencingToken)
            };
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(
                _checkpoints.TryGetValue(runId.Value, out var checkpoint)
                    ? checkpoint
                    : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removed = 0;
        lock (_gate)
        {
            foreach (var runId in runIds)
            {
                if (_checkpoints.Remove(runId.Value)) removed++;
            }
        }

        return ValueTask.FromResult(removed);
    }
}

/// <summary>A checkpoint store that keeps nothing.</summary>
public sealed class NoOpRunCheckpointStore : IRunCheckpointStore
{
    /// <inheritdoc />
    public ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentRunCheckpoint?>(null);
}
