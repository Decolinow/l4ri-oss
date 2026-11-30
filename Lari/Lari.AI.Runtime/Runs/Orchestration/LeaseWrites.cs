using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// The writes of a worker that holds a run's lease, in one place. With a fencing token (see <see cref="RunFencing"/>)
/// they call the fenced members of the ports and report whether the store accepted the write; with
/// <see cref="RunFencing.Unfenced"/> (a lock service that issues no tokens) they call the original members, exactly as
/// before fencing existed, so a store or a test double that knows nothing about fencing sees the calls it always saw.
/// </summary>
internal static class LeaseWrites
{
    public static async ValueTask<bool> UpsertAsync(
        this IRunCheckpointStore store, AgentRunCheckpoint checkpoint, long fencingToken, CancellationToken cancellationToken)
    {
        if (fencingToken == RunFencing.Unfenced)
        {
            await store.UpsertAsync(checkpoint, cancellationToken);
            return true;
        }

        return await store.TryUpsertAsync(checkpoint with { FencingToken = fencingToken }, cancellationToken);
    }

    public static async ValueTask<bool> HeartbeatAsync(
        this IRunStore store, AgentRunId runId, DateTimeOffset at, long fencingToken, CancellationToken cancellationToken)
    {
        if (fencingToken == RunFencing.Unfenced)
        {
            await store.RecordHeartbeatAsync(runId, at, cancellationToken);
            return true;
        }

        return await store.TryRecordHeartbeatAsync(runId, at, fencingToken, cancellationToken);
    }

    public static async ValueTask<bool> CompleteAsync(
        this IRunStore store, RunCompletion completion, long fencingToken, CancellationToken cancellationToken)
    {
        if (fencingToken == RunFencing.Unfenced)
        {
            await store.CompleteAsync(completion, cancellationToken);
            return true;
        }

        return await store.TryCompleteAsync(completion with { FencingToken = fencingToken }, cancellationToken);
    }

    public static async ValueTask<bool> PublishAsync(
        this IRunEventBus bus, AgentRunEvent runEvent, long fencingToken, CancellationToken cancellationToken)
    {
        if (fencingToken == RunFencing.Unfenced)
        {
            await bus.PublishAsync(runEvent, cancellationToken);
            return true;
        }

        return await bus.TryPublishAsync(runEvent, fencingToken, cancellationToken);
    }

    /// <summary>Records the token in the bus without publishing; a no-op (accepted) without a token.</summary>
    public static async ValueTask<bool> FenceAsync(
        this IRunEventBus bus, AgentRunId runId, long fencingToken, CancellationToken cancellationToken)
        => fencingToken == RunFencing.Unfenced || await bus.TryFenceAsync(runId, fencingToken, cancellationToken);
}
