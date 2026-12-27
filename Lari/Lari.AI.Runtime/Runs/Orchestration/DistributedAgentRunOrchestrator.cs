using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Processes a run under an exclusive, renewable Redis-backed lease so that
/// only one of several cooperating API/runtime instances executes it at a
/// time. The lease is renewed for the duration of processing; if renewal
/// fails (ownership was lost because the lease expired and another node
/// claimed it), processing is cancelled rather than continuing to run
/// unprotected.
/// </summary>
/// <remarks>
/// <para>
/// Every lease acquisition carries a fencing token (epoch) that grows with each acquisition of the run's lease
/// (<see cref="IDistributedLockHandle.FencingToken"/>). The orchestrator records it in the stores when it takes the run
/// (heartbeat, event bus, checkpoint) and the runtime sends it with the events it publishes, so a worker whose lease was
/// taken over cannot write any more: the stores refuse its writes, and the refusal makes it stop. It then throws
/// <see cref="RunLeaseLostException"/> and touches nothing of the run, not even the cancellation flag. Fencing is
/// active when the lock service issues tokens and the stores implement fencing; otherwise every write behaves as it
/// did before.
/// </para>
/// </remarks>
public sealed class DistributedAgentRunOrchestrator : IAgentRunOrchestrator
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultRenewalInterval = TimeSpan.FromTicks(LeaseDuration.Ticks / 2);

    private readonly IAgentRuntime _runtime;
    private readonly IRunStore _runStore;
    private readonly IDistributedLockService _lockService;
    private readonly IRunCheckpointStore _checkpointStore;
    private readonly IRunCancellationStore _cancellationStore;
    private readonly ISkillActivationStore? _skillActivationStore;
    private readonly IRunEventBus? _eventBus;
    private readonly RunOwnershipRegistry _ownerships;
    private readonly ILogger<DistributedAgentRunOrchestrator> _logger;
    private readonly TimeSpan _renewalInterval;
    private readonly TimeSpan? _cancellationPollInterval;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Creates the orchestrator; it holds a distributed lock on each run and renews it every <paramref name="renewalInterval"/>.
    /// </summary>
    public DistributedAgentRunOrchestrator(
        IAgentRuntime runtime,
        IRunStore runStore,
        IDistributedLockService lockService,
        ILogger<DistributedAgentRunOrchestrator> logger,
        TimeSpan? renewalInterval = null,
        IRunCheckpointStore? checkpointStore = null,
        IRunCancellationStore? cancellationStore = null,
        TimeSpan? cancellationPollInterval = null,
        ISkillActivationStore? skillActivationStore = null,
        IRunEventBus? eventBus = null,
        RunOwnershipRegistry? ownerships = null,
        TimeProvider? timeProvider = null)
    {
        _ownerships = ownerships ?? RunOwnershipRegistry.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _runtime = runtime;
        _runStore = runStore;
        _lockService = lockService;
        _checkpointStore = checkpointStore ?? new NoOpRunCheckpointStore();
        _cancellationStore = cancellationStore ?? new InMemoryRunCancellationStore();
        _logger = logger;
        _renewalInterval = renewalInterval ?? DefaultRenewalInterval;
        _cancellationPollInterval = cancellationPollInterval;
        _skillActivationStore = skillActivationStore;
        _eventBus = eventBus;
    }

    /// <summary>What the inner iteration tells the outer one about the lease.</summary>
    private sealed class LeaseState
    {
        public volatile RunOwnership? Ownership;

        public bool Lost => Ownership?.IsLost == true;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> ProcessRunAsync(
        AgentRunId runId,
        string tenantId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var lease = new LeaseState();
        await using var inner = ProcessCoreAsync(runId, tenantId, lease, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await inner.MoveNextAsync();
            }
            catch (Exception exception) when (lease.Lost && exception is not RunLeaseLostException)
            {
                // Whatever stopped the processing, the run is another worker's now: callers must not fail it.
                throw new RunLeaseLostException(runId, exception);
            }

            if (!hasNext)
            {
                yield break;
            }

            yield return inner.Current;
        }
    }

    private async IAsyncEnumerable<AgentRunEvent> ProcessCoreAsync(
        AgentRunId runId,
        string tenantId,
        LeaseState lease,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var lockKey = $"run_lock:{runId.Value}";
        var lockHandle = await _lockService.AcquireLockAsync(lockKey, LeaseDuration, cancellationToken);
        if (lockHandle is null)
        {
            // A decision is persisted before the approval endpoint dispatches
            // this method. The original worker can still be releasing its
            // lease after publishing ApprovalRequested, so retry only when
            // the durable run proves this is an approved continuation. Other
            // duplicate dispatches remain a fast no-op.
            var pendingRun = await _runStore.GetAsync(runId, tenantId, cancellationToken);
            if (!AgentRunDispatch.IsReadyToContinue(pendingRun))
            {
                _logger.LogWarning("Execution for run {RunId} is already being processed by another node.", runId);
                yield break;
            }

            while (lockHandle is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
                lockHandle = await _lockService.AcquireLockAsync(lockKey, LeaseDuration, cancellationToken);
            }
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? renewalTask = null;
        Task? watcherTask = null;
        RunOwnership? ownership = null;
        var terminalEventObserved = false;

        try
        {
            // Inside the try, so a cancellation of the first heartbeat still releases the lease.
            var fencingToken = lockHandle.FencingToken;
            ownership = _ownerships.Begin(runId, fencingToken, () => CancelQuietly(linkedCts));
            lease.Ownership = ownership;

            // Taking the run: record the token in every fenced store before anything else is read or written, so the
            // previous holder is shut out first and the sequence the runtime reads next includes whatever it published.
            if (!await TryClaimAsync(runId, fencingToken, linkedCts.Token))
            {
                _logger.LogWarning(
                    "Run {RunId} was not taken: a store already holds a higher fencing token than {FencingToken}.",
                    runId,
                    fencingToken);
                ownership.MarkLost();
                yield break;
            }

            renewalTask = RenewLeaseUntilCancelledOrLostAsync(runId, lockHandle, linkedCts, ownership);
            watcherTask = RunCancellationWatcher.WatchAsync(
                _cancellationStore, runId, linkedCts, linkedCts.Token, _cancellationPollInterval, _logger);

            var run = await _runStore.GetAsync(runId, tenantId, linkedCts.Token);
            if (run is null)
            {
                yield break;
            }

            // A cancellation requested while the run waited for a worker is honoured now, before anything of the run starts.
            if (run.State is AgentRunState.Created or AgentRunState.Queued
                && await IsCancellationRequestedQuietlyAsync(runId, linkedCts.Token))
            {
                if (await UnownedRunCancellation.EndAsync(run, fencingToken, _runStore, _eventBus, _timeProvider, _logger, CancellationToken.None))
                {
                    _logger.LogInformation("Run {RunId} was cancelled before it started: a cancellation had been requested while it waited.", runId);
                }
                else
                {
                    ownership.MarkLost();
                }

                yield break;
            }

            var initialCheckpoint = await AgentRunDispatch.InitialCheckpointAsync(_checkpointStore, run, linkedCts.Token);
            if (!await _checkpointStore.UpsertAsync(initialCheckpoint, fencingToken, linkedCts.Token))
            {
                _logger.LogWarning("The checkpoint store refused the first write for run {RunId}; this worker was replaced.", runId);
                ownership.MarkLost();
                throw new RunLeaseLostException(runId);
            }

            await using var dispatch = AgentRunDispatch.DispatchAsync(_runtime, run, linkedCts.Token)
                .GetAsyncEnumerator(linkedCts.Token);
            while (true)
            {
                // An async iterator runs each step in the context of whoever advances it, so the ownership of this
                // processing is set before every step: the runtime reads it to find the fencing token of the lease it runs
                // under, whatever else the registry holds for the run id.
                RunOwnership.Current = ownership;
                if (!await dispatch.MoveNextAsync())
                {
                    break;
                }

                var evt = dispatch.Current;
                // Cancellation is requested through the shared store, which cancels
                // linkedCts before the runtime emits its terminal RunCancelled event.
                // Persist terminal checkpoints even when that processing token is
                // already cancelled, or the API would turn a successful cancellation
                // into a failed run while unwinding the event iterator.
                //
                // The same holds for the events that arrive while the cancellation is being observed (the model was still
                // streaming): their checkpoint is written under the host's own token, not the processing token that the
                // person's cancel request has just cancelled. A cancelled write here would throw out of the orchestrator and the
                // caller would end the run as RunFailed ("The operation was canceled.") instead of RunCancelled. A host
                // shutdown still cancels the write. A lease taken over by another worker is refused by the fencing token.
                var checkpointCancellationToken = IsTerminal(evt.Type)
                    ? CancellationToken.None
                    : cancellationToken;
                if (!await _checkpointStore.UpsertAsync(
                        new AgentRunCheckpoint(
                            run.Id,
                            DeriveCheckpointState(run.State, evt.Type),
                            evt.Sequence,
                            evt.Timestamp)
                        {
                            TenantId = run.TenantId,
                            LastEventType = evt.Type,
                            LastMessage = evt.Message
                        },
                        fencingToken,
                        checkpointCancellationToken))
                {
                    // A newer lease holder has taken the run over: stop, and let nothing else out of this worker.
                    _logger.LogWarning(
                        "The checkpoint store refused a write for run {RunId} (sequence {Sequence}); this worker was replaced.",
                        runId,
                        evt.Sequence);
                    ownership.MarkLost();
                    throw new RunLeaseLostException(runId);
                }

                await RunCancellationOrigin.RecordIfCausedBySystemAsync(evt, runId, cancellationToken, _cancellationStore);
                terminalEventObserved |= IsTerminal(evt.Type);
                yield return evt;
            }
        }
        finally
        {
            linkedCts.Cancel();
            ownership?.End();
            if (renewalTask is not null)
            {
                try
                {
                    await renewalTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (watcherTask is not null)
            {
                try
                {
                    await watcherTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            // Another worker owns the run once this one was replaced: its cancellation flag and skill activations are
            // not ours to clear.
            var ownsRun = ownership?.IsLost != true;
            try
            {
                // A cancel requested just before the run paused for approval must not outlive the pause: a
                // later approval would resume the run into the old flag. It is honoured now.
                if (ownsRun
                    && !terminalEventObserved
                    && await _cancellationStore.IsCancellationRequestedAsync(runId, CancellationToken.None))
                {
                    var paused = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
                    if (paused is not null && AgentRunTransitions.IsPaused(paused.State))
                    {
                        try
                        {
                            await _runtime.CancelWaitingRunAsync(runId, tenantId, CancellationToken.None);
                        }
                        catch (InvalidOperationException)
                        {
                            // An approval claimed the run first; the flag is cleared below all the same.
                        }
                    }
                }

                if (ownsRun)
                {
                    await _cancellationStore.ClearAsync(runId, CancellationToken.None);
                    if (terminalEventObserved && _skillActivationStore is not null)
                    {
                        await _skillActivationStore.ClearAsync(runId, CancellationToken.None);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Cleanup after processing run {RunId} failed.", runId);
            }

            await lockHandle.DisposeAsync();
        }
    }

    // A store that cannot answer means "not requested": the watcher asks again while the run executes.
    private async Task<bool> IsCancellationRequestedQuietlyAsync(AgentRunId runId, CancellationToken cancellationToken)
    {
        try
        {
            return await _cancellationStore.IsCancellationRequestedAsync(runId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The cancellation check before starting run {RunId} failed; the run starts and the watcher checks again.", runId);
            return false;
        }
    }

    private static AgentRunState DeriveCheckpointState(AgentRunState current, AgentRunEventType evt)
        => evt switch
        {
            AgentRunEventType.RunStarted => AgentRunState.Running,
            AgentRunEventType.ApprovalRequested => AgentRunState.WaitingForApproval,
            AgentRunEventType.UserQuestionAsked => AgentRunState.WaitingForInput,
            AgentRunEventType.RunCompleted => AgentRunState.Completed,
            AgentRunEventType.RunFailed => AgentRunState.Failed,
            AgentRunEventType.BudgetExceeded => AgentRunState.Failed,
            AgentRunEventType.ContextLimitExceeded => AgentRunState.Failed,
            AgentRunEventType.RunCancelled => AgentRunState.Cancelled,
            _ => current
        };

    private static bool IsTerminal(AgentRunEventType type)
        => type is AgentRunEventType.RunCompleted
            or AgentRunEventType.RunFailed
            or AgentRunEventType.RunCancelled
            or AgentRunEventType.BudgetExceeded
            or AgentRunEventType.ContextLimitExceeded;

    private async Task RenewLeaseUntilCancelledOrLostAsync(
        AgentRunId runId,
        IDistributedLockHandle handle,
        CancellationTokenSource ownerCts,
        RunOwnership ownership)
    {
        try
        {
            while (!ownerCts.IsCancellationRequested)
            {
                await Task.Delay(_renewalInterval, ownerCts.Token);
                var renewed = await handle.RenewAsync(ownerCts.Token);
                if (!renewed)
                {
                    _logger.LogWarning(
                        "Lost ownership of lease {ResourceKey}; cancelling run processing.",
                        handle.ResourceKey);
                    ownership.MarkLost();
                    ownerCts.Cancel();
                    return;
                }

                if (!await RecordHeartbeatAsync(runId, handle.FencingToken, ownerCts.Token))
                {
                    _logger.LogWarning(
                        "The run store holds a higher fencing token than {FencingToken} for run {RunId}; cancelling run processing.",
                        handle.FencingToken,
                        runId);
                    ownership.MarkLost();
                    ownerCts.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // A failed renewal (for example the lock store is unreachable) means ownership can no
            // longer be proven, so processing stops exactly as it does when renewal reports loss.
            _logger.LogWarning(
                exception,
                "Lease renewal failed for {ResourceKey}; cancelling run processing.",
                handle.ResourceKey);
            ownership.MarkLost();
            ownerCts.Cancel();
        }
    }

    /// <summary>
    /// Persists the liveness signal that <see cref="Lari.AI.Runtime.Runs.Application.AbandonedRunRecoveryService"/> uses to choose
    /// candidates. A failed write is logged rather than thrown: the lease remains the authority, and
    /// a missed heartbeat only makes the sweep probe this run one extra time.
    /// </summary>
    /// <returns><c>false</c> only when the store refused the heartbeat because it holds a higher fencing token.</returns>
    private async Task<bool> RecordHeartbeatAsync(AgentRunId runId, long fencingToken, CancellationToken cancellationToken)
    {
        try
        {
            return await _runStore.HeartbeatAsync(runId, _timeProvider.GetUtcNow(), fencingToken, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Failed to record heartbeat for run {RunId}.", runId);
            return true;
        }
    }

    /// <summary>
    /// Records the lease's fencing token in the run store (with the first heartbeat) and in the event bus. <c>false</c>
    /// means a store already holds a higher token: another worker owns the run.
    /// </summary>
    private async Task<bool> TryClaimAsync(AgentRunId runId, long fencingToken, CancellationToken cancellationToken)
    {
        if (!await RecordHeartbeatAsync(runId, fencingToken, cancellationToken))
        {
            return false;
        }

        return _eventBus is null || await _eventBus.FenceAsync(runId, fencingToken, cancellationToken);
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The processing already ended.
        }
    }
}
