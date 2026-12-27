using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Processes a run directly against the local runtime. Used when there is only
/// one API/runtime instance, so no cross-node coordination is required.
/// </summary>
/// <remarks>
/// Still guards against <em>concurrent</em> duplicate calls for the same run
/// within this process (e.g. a double-clicked "resume" or a retried HTTP
/// request racing the original) with an in-process guard, mirroring the
/// exclusivity <see cref="DistributedAgentRunOrchestrator"/> gets for free
/// from its Redis lease. Without it, two concurrent calls could both pass the
/// dispatch check and invoke a non-idempotent tool twice.
/// </remarks>
public sealed class SingleNodeAgentRunOrchestrator : IAgentRunOrchestrator, ILocalRunExecution
{
    private readonly IAgentRuntime _runtime;
    private readonly IRunStore _runStore;
    private readonly IRunCheckpointStore _checkpointStore;
    private readonly IRunCancellationStore _cancellationStore;
    private readonly ISkillActivationStore? _skillActivationStore;
    private readonly ILogger<SingleNodeAgentRunOrchestrator> _logger;
    private readonly TimeSpan? _cancellationPollInterval;
    private readonly ConcurrentDictionary<Guid, byte> _processing = new();

    /// <summary>Creates the orchestrator; the checkpoint store and the other dependencies are optional.</summary>
    public SingleNodeAgentRunOrchestrator(
        IAgentRuntime runtime,
        IRunStore runStore,
        ILogger<SingleNodeAgentRunOrchestrator>? logger = null,
        IRunCheckpointStore? checkpointStore = null,
        IRunCancellationStore? cancellationStore = null,
        TimeSpan? cancellationPollInterval = null,
        ISkillActivationStore? skillActivationStore = null)
    {
        _runtime = runtime;
        _runStore = runStore;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SingleNodeAgentRunOrchestrator>.Instance;
        _checkpointStore = checkpointStore ?? new NoOpRunCheckpointStore();
        _cancellationStore = cancellationStore ?? new InMemoryRunCancellationStore();
        _cancellationPollInterval = cancellationPollInterval;
        _skillActivationStore = skillActivationStore;
    }

    /// <inheritdoc />
    public IDisposable? TryHoldIdleRun(AgentRunId runId)
        => _processing.TryAdd(runId.Value, 0) ? new IdleRunHold(_processing, runId.Value) : null;

    private sealed class IdleRunHold(ConcurrentDictionary<Guid, byte> processing, Guid runId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                processing.TryRemove(runId, out _);
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> ProcessRunAsync(
        AgentRunId runId,
        string tenantId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_processing.TryAdd(runId.Value, 0))
        {
            // Approval is recorded before the API dispatches the continuation.
            // The original iterator may still be unwinding after it emitted
            // ApprovalRequested, so a second dispatch can arrive while the
            // in-process guard is held. Wait only for that actionable case;
            // duplicate calls for an active/terminal run retain the cheap
            // no-op behavior.
            var pendingRun = await _runStore.GetAsync(runId, tenantId, cancellationToken);
            if (!AgentRunDispatch.IsReadyToContinue(pendingRun))
            {
                _logger.LogWarning("Execution for run {RunId} is already being processed.", runId);
                yield break;
            }

            while (!_processing.TryAdd(runId.Value, 0))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watcherTask = RunCancellationWatcher.WatchAsync(
            _cancellationStore, runId, linkedCts, linkedCts.Token, _cancellationPollInterval, _logger);
        var terminalEventObserved = false;

        try
        {
            var run = await _runStore.GetAsync(runId, tenantId, linkedCts.Token);
            if (run is null)
            {
                yield break;
            }

            await _checkpointStore.UpsertAsync(
                await AgentRunDispatch.InitialCheckpointAsync(_checkpointStore, run, linkedCts.Token),
                linkedCts.Token);

            await foreach (var evt in AgentRunDispatch.DispatchAsync(_runtime, run, linkedCts.Token))
            {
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
                await _checkpointStore.UpsertAsync(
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
                    checkpointCancellationToken);

                await RunCancellationOrigin.RecordIfCausedBySystemAsync(evt, runId, cancellationToken, _cancellationStore);
                terminalEventObserved |= IsTerminal(evt.Type);
                yield return evt;
            }
        }
        finally
        {
            linkedCts.Cancel();
            try
            {
                await watcherTask;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                // A cancel requested just before the run paused for approval must not outlive the pause: a
                // later approval would resume the run into the old flag. It is honoured now.
                if (!terminalEventObserved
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

                await _cancellationStore.ClearAsync(runId, CancellationToken.None);
                if (terminalEventObserved && _skillActivationStore is not null)
                {
                    await _skillActivationStore.ClearAsync(runId, CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Cleanup after processing run {RunId} failed.", runId);
            }

            _processing.TryRemove(runId.Value, out _);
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
}
