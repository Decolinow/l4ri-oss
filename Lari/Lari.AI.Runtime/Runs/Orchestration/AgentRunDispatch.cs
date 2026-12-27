using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using System.Runtime.CompilerServices;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Shared run-state dispatch used by every <see cref="IAgentRunOrchestrator"/>
/// implementation: rebuild the request for a fresh run, or resume an
/// approval-gated one. Non-actionable states (already running, completed,
/// failed) yield nothing.
/// </summary>
internal static class AgentRunDispatch
{
    /// <summary>
    /// Whether a waiting run can go on right now: its pending approval was decided or its question got a response, or it
    /// waits for none of these nor a delegated child (the child's result was recorded and the run was handed over to continue).
    /// Such a dispatch is retried while the previous worker still releases its lease; any other duplicate stays a no-op.
    /// </summary>
    public static bool IsReadyToContinue(AgentRun? run)
        => run is { ToolCallCheckpoint: { } checkpoint }
            && AgentRunTransitions.IsPaused(run.State)
            && (checkpoint.ApprovalGranted is not null
                || checkpoint.UserQuestion?.Response is not null
                || (checkpoint.WaitingForApprovalCallId is null
                    && checkpoint.WaitingForDelegation is null
                    && checkpoint.UserQuestion is null));

    /// <summary>
    /// The checkpoint written when a dispatch takes the run. It carries the run's current state and keeps what the
    /// stored checkpoint already says about the last event: a duplicate dispatch of a finished run, or a resume after an
    /// approval, must not move the last sequence back to 0. A run with no checkpoint yet starts at sequence 0.
    /// </summary>
    public static async ValueTask<AgentRunCheckpoint> InitialCheckpointAsync(
        IRunCheckpointStore checkpointStore,
        AgentRun run,
        CancellationToken cancellationToken)
    {
        // The run record proves whose checkpoint this is, so one stored before checkpoints carried a tenant is adopted here (and stamped
        // below); a tenant-scoped read never returns it.
        var existing = await checkpointStore.GetAsync(run.Id, cancellationToken);
        if (existing?.TenantId is { } owner && !string.Equals(owner, run.TenantId, StringComparison.Ordinal)) existing = null;
        return new AgentRunCheckpoint(
            run.Id,
            run.State,
            existing?.LastSequence ?? 0,
            DateTimeOffset.UtcNow)
        {
            TenantId = run.TenantId,
            LastEventType = existing?.LastEventType,
            LastMessage = existing?.LastMessage
        };
    }

    public static async IAsyncEnumerable<AgentRunEvent> DispatchAsync(
        IAgentRuntime runtime,
        AgentRun run,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (run.State is AgentRunState.Created or AgentRunState.Queued)
        {
            var request = new AgentRunRequest(run.AgentId, run.Input)
            {
                RunId = run.Id.Value,
                VersionId = Lari.AI.Core.Agents.Domain.AgentDraftVersions.PinOf(run.VersionId),
                SessionId = run.SessionId,
                TenantId = run.TenantId,
                UserId = run.UserId,
                ExecutionMode = run.ExecutionMode,
                ChatClientNameOverride = run.ResolvedChatClientName,
                ModelIdOverride = run.ResolvedModelId,
                AttachmentFileIds = run.AttachmentFileIds,
                MediaReferences = run.MediaReferences,
                AllowsUserQuestions = run.AllowsUserQuestions,
                TemperatureOverride = run.TemperatureOverride,
                BatchProcessing = run.BatchProcessing,
                PermissionCeiling = run.PermissionCeiling,
                RequireApprovalForChanges = run.RequireApprovalForChanges,
                InputOrigin = run.InputOrigin
            };

            await foreach (var evt in runtime.RunAsync(request, cancellationToken))
            {
                yield return evt;
            }
        }
        else if (AgentRunTransitions.IsPaused(run.State))
        {
            await foreach (var evt in runtime.ResumeAsync(run.Id, run.TenantId, cancellationToken))
            {
                yield return evt;
            }
        }
    }
}
