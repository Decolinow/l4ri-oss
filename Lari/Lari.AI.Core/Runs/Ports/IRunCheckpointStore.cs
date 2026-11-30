using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>Stores the latest checkpoint of each run.</summary>
public interface IRunCheckpointStore
{
    /// <summary>Stores the checkpoint, replacing the previous one of the run.</summary>
    ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default);
    /// <summary>Returns the checkpoint of the run, or <c>null</c>.</summary>
    ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="checkpoint"/> as <see cref="UpsertAsync"/> does, unless the store has already accepted a
    /// higher <see cref="AgentRunCheckpoint.FencingToken"/> for the run (see <see cref="RunFencing"/>): then nothing
    /// changes and the result is <c>false</c>. The check and the write are one atomic step. A checkpoint with token
    /// <see cref="RunFencing.Unfenced"/> (0) is never refused and keeps the stored token.
    /// </summary>
    /// <remarks>
    /// A default interface member: a store that does not implement fencing writes unconditionally and returns
    /// <c>true</c>. A decorator around a store must override it and forward the call, or the fencing of the inner store
    /// is bypassed. A fencing store also applies the rule in <see cref="UpsertAsync"/> (a stale write is dropped there).
    /// </remarks>
    async ValueTask<bool> TryUpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        await UpsertAsync(checkpoint, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
