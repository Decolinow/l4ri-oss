using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>Runs agents: starts runs, resumes runs paused for approval and decides pending approvals.</summary>
public interface IAgentRuntime
{
    /// <summary>
    /// Starts a run for <paramref name="request"/> and streams its run events until it ends or pauses.
    /// </summary>
    IAsyncEnumerable<AgentRunEvent> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes a run paused for approval. The run must belong to <paramref name="tenantId"/>; another tenant's run
    /// is reported as not found.
    /// </summary>
    IAsyncEnumerable<AgentRunEvent> ResumeAsync(
        AgentRunId runId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves the call a run is paused on and records <paramref name="decidedBy"/> as the approver on the call's
    /// <see cref="AgentRunEventType.ToolCallStarted"/> event. The run must belong to <paramref name="tenantId"/>.
    /// </summary>
    Task ApproveToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? decidedBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rejects the call a run is paused on and records <paramref name="decidedBy"/> as the decider on the rejection
    /// event. The run must belong to <paramref name="tenantId"/>.
    /// </summary>
    Task RejectToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? reason = null,
        string? decidedBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends a run that is waiting for an approval as <c>Cancelled</c>. The paused call is dropped and can no longer be
    /// approved or resumed. Runtimes without waiting-run support throw.
    /// </summary>
    Task CancelWaitingRunAsync(
        AgentRunId runId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This agent runtime cannot cancel a run that is waiting for approval.");
}
