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
    /// Approves like the overload without values and records the statements the person made, for a tool that declares an
    /// <see cref="Tools.Domain.ApprovalRequirement"/>. Throws <see cref="Tools.Domain.ApprovalAttestationException"/> when they are
    /// missing or invalid. A runtime that does not collect statements refuses any.
    /// </summary>
    Task ApproveToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? decidedBy,
        IReadOnlyDictionary<string, string>? values,
        CancellationToken cancellationToken)
        => values is null or { Count: 0 }
            ? ApproveToolAsync(runId, tenantId, toolCallId, decidedBy, cancellationToken)
            : throw new NotSupportedException("This runtime does not collect approval statements.");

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
    /// Records the answers to the question a run waits on; the caller then resumes the run. The run must belong to
    /// <paramref name="tenantId"/>, and the caller has checked that its user is the run's owner. Throws
    /// <see cref="UserQuestionAnswerException"/> when the answers do not fit the questions and <see cref="InvalidOperationException"/> when
    /// the run is not waiting for that question (already answered, dismissed or expired). Runtimes without questions throw.
    /// </summary>
    Task AnswerUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        IReadOnlyList<UserQuestionAnswer> answers,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This agent runtime does not ask user questions.");

    /// <summary>
    /// Records that the user skipped the question; the caller then resumes the run, which is told to continue without an answer. Fails
    /// like <see cref="AnswerUserQuestionAsync"/>.
    /// </summary>
    Task DismissUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This agent runtime does not ask user questions.");

    /// <summary>
    /// Records that nobody answered in time; the caller then resumes the run. Fails like <see cref="AnswerUserQuestionAsync"/>.
    /// </summary>
    Task ExpireUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This agent runtime does not ask user questions.");

    /// <summary>
    /// Dismisses the question a root run waits on, its own or a delegated child's, because its user moved on: the run and the children
    /// it waits on end as <c>Cancelled</c> without another model call, and the dismissal is stored as the result of the call. False when
    /// the run waits for no open question. The default does nothing.
    /// </summary>
    Task<bool> SupersedeUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>
    /// Ends a run that is waiting for an approval or for an answer as <c>Cancelled</c>. The paused call is dropped and can no longer be
    /// approved, answered or resumed. Runtimes without waiting-run support throw.
    /// </summary>
    Task CancelWaitingRunAsync(
        AgentRunId runId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This agent runtime cannot cancel a run that is waiting for approval.");
}
