using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Ends a run as <see cref="AgentRunState.Cancelled"/> straight away when nobody is executing it. A cancellation request normally
/// reaches the worker that owns the run through <see cref="IRunCancellationStore"/>; a run that is still queued, or whose worker is
/// gone, has no such worker, and a request that waits for one can expire before anybody reads it.
/// </summary>
public static class UnownedRunCancellation
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Cancels the run when no worker holds its coordination lease (<c>run_lock:{id}</c>): the lease is taken for the duration of the
    /// write, so a worker that starts at the same moment does not run it. A run that is not <c>Created</c>, <c>Queued</c> or
    /// <c>Running</c>, or whose lease is held, is left alone.
    /// </summary>
    /// <returns><c>true</c> when this call ended the run; <c>false</c> when a worker owns it (the caller leaves the request to that
    /// worker) or the run is not in a state that can be ended here.</returns>
    public static async Task<bool> TryCancelAsync(
        AgentRun run,
        IRunStore runStore,
        IRunEventBus eventBus,
        IDistributedLockService locks,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(locks);

        if (run.State is not (AgentRunState.Created or AgentRunState.Queued or AgentRunState.Running))
        {
            return false;
        }

        var handle = await locks.AcquireLockAsync($"run_lock:{run.Id.Value}", LeaseDuration, cancellationToken);
        if (handle is null)
        {
            return false;
        }

        await using (handle)
        {
            var current = await runStore.GetAsync(run.Id, run.TenantId, cancellationToken);
            if (current is null || current.State is not (AgentRunState.Created or AgentRunState.Queued or AgentRunState.Running))
            {
                return false;
            }

            return await EndAsync(current, handle.FencingToken, runStore, eventBus, timeProvider, logger, cancellationToken);
        }
    }

    /// <summary>
    /// Ends the run as cancelled on behalf of the holder of its lease (<paramref name="fencingToken"/>): records the fencing token in
    /// the event bus, completes the run in the store and publishes <see cref="AgentRunEventType.RunCancelled"/>. Used by the worker
    /// that finds a cancellation request before it starts the run.
    /// </summary>
    /// <returns><c>false</c> when a store holds a newer fencing token or the state changed first: another worker owns the run.</returns>
    public static async Task<bool> EndAsync(
        AgentRun run,
        long fencingToken,
        IRunStore runStore,
        IRunEventBus? eventBus,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (eventBus is not null && !await eventBus.FenceAsync(run.Id, fencingToken, cancellationToken))
        {
            logger?.LogWarning("Run {RunId} was not cancelled directly; the event bus holds a newer fencing token than {FencingToken}.", run.Id, fencingToken);
            return false;
        }

        try
        {
            if (!await runStore.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Cancelled, now), fencingToken, cancellationToken))
            {
                logger?.LogWarning("Run {RunId} was not cancelled directly; the run store holds a newer fencing token than {FencingToken}.", run.Id, fencingToken);
                return false;
            }
        }
        catch (InvalidOperationException)
        {
            // A state transition won between the read and the write: the run is not ours to end.
            return false;
        }

        if (eventBus is null)
        {
            return true;
        }

        var lastSequence = await eventBus.GetLastSequenceAsync(run.Id, cancellationToken);
        if (!await eventBus.PublishAsync(
                new AgentRunEvent(AgentRunEventType.RunCancelled, "Run cancelled.", now)
                {
                    RunId = run.Id,
                    TenantId = run.TenantId,
                    SessionId = run.SessionId,
                    Sequence = lastSequence + 1
                },
                fencingToken,
                cancellationToken))
        {
            logger?.LogWarning("The event bus refused the RunCancelled event of run {RunId}.", run.Id);
        }

        return true;
    }
}
