namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// Durable checkpoint for a model tool-call round. Keeping the complete round
/// and the results already produced makes an approval pause resumable on a
/// different API replica without invoking earlier tools again. The run-wide loop
/// counters (<see cref="ToolCallCount"/>, <see cref="DelegationCount"/>,
/// <see cref="IterationCount"/>) are carried so MaxToolCalls, MaxChildAgents and
/// MaxIterations keep counting across approval rounds; they are null on checkpoints
/// written before they were persisted. <see cref="TranscriptJson"/> carries the model
/// transcript of a run that has no durable chat history (a delegated child, or a run without a
/// session) while it waits, so any instance can resume it; it is null when the run has durable history,
/// on checkpoints written before it existed, and after the run resumes. It holds the tenant's prompts and
/// tool results: it is never logged and never returned by an API.
/// A CLI attempt that paused for approval has no model round to replay: its checkpoint
/// names the pending approval record in <see cref="CliApprovalId"/> and counts the pauses so far in <see cref="CliPauseCount"/>,
/// and the resume starts a new attempt on the same run.
/// </summary>
/// <param name="Calls">The tool calls of the paused round, in the order the model asked for them.</param>
/// <param name="CompletedCalls">The results already produced in this round; they are not run again on resume.</param>
/// <param name="WaitingForApprovalCallId">Id of the call that waits for a person; null when none does.</param>
/// <param name="ApprovalGranted">The decision once taken: true approved, false rejected, null still open.</param>
/// <param name="ApprovalReason">The reason given with a rejection.</param>
/// <param name="CreatedAt">When the checkpoint was written.</param>
/// <param name="ApprovalDecidedBy">The user that decided.</param>
/// <param name="ToolCallCount">Tool calls made so far in the run.</param>
/// <param name="DelegationCount">Child agents started so far in the run.</param>
/// <param name="IterationCount">Model iterations done so far in the run.</param>
/// <param name="WaitingForDelegation">The delegation the run waits on, when an approval inside a child holds it.</param>
/// <param name="TranscriptJson">The serialized model transcript of a run without durable history; null otherwise. Sensitive: never log it or return it from an API.</param>
/// <param name="CliApprovalId">The pending approval record of a paused CLI attempt.</param>
/// <param name="CliPauseCount">How many times a CLI attempt of this run has paused so far.</param>
/// <param name="BrandId">The brand the run was pinned to by its host (<see cref="AgentRunRequest.BrandId"/>), so a continuation on another node keeps it; null when none.</param>
/// <param name="ChannelId">The channel the run was pinned to (<see cref="AgentRunRequest.ChannelId"/>); null when none.</param>
/// <param name="ApprovalTermsHash">The <see cref="Tools.Domain.ApprovalRequirement.TermsHash"/> shown when the run paused; null when the call needs no statements.</param>
/// <param name="ApprovalValues">The statements accepted with the decision; null when none.</param>
/// <param name="RootBudget">The delegation tree's shared counters when the run paused (<see cref="RootRunBudget"/>), so the tree-wide limits keep counting after the approval; null on older checkpoints.</param>
public sealed record ToolCallCheckpoint(
    IReadOnlyList<ToolCallCheckpointEntry> Calls,
    IReadOnlyList<ToolCallCheckpointResult> CompletedCalls,
    string? WaitingForApprovalCallId = null,
    bool? ApprovalGranted = null,
    string? ApprovalReason = null,
    DateTimeOffset? CreatedAt = null,
    string? ApprovalDecidedBy = null,
    int? ToolCallCount = null,
    int? DelegationCount = null,
    int? IterationCount = null,
    ToolCallDelegationWait? WaitingForDelegation = null,
    string? TranscriptJson = null,
    Guid? CliApprovalId = null,
    int? CliPauseCount = null,
    string? BrandId = null,
    string? ChannelId = null,
    RootRunBudgetSnapshot? RootBudget = null,
    string? ApprovalTermsHash = null,
    IReadOnlyDictionary<string, string>? ApprovalValues = null)
{
    /// <summary>
    /// How long the run had been executing, over all its legs, when this checkpoint was written. The time it waits for a person
    /// is not counted, so a resume gets what is left of the run's duration limit. Null on older checkpoints.
    /// </summary>
    public TimeSpan? ActiveDuration { get; init; }

    /// <summary>Tool calls of the run so far by tool name, for an agent's per-tool limits. Null when none was made.</summary>
    public IReadOnlyDictionary<string, int>? CallsByTool { get; init; }

    /// <summary>Tokens the run had spent from its task budget (generated and read from tools). Null on older checkpoints.</summary>
    public long? TaskTokensSpent { get; init; }

    /// <summary>The part of <see cref="TaskTokensSpent"/> a compaction removed from the history. Null on older checkpoints.</summary>
    public long? TaskTokensRemoved { get; init; }

    /// <summary>Kept from <see cref="AgentRunRequest.RetainTranscript"/> so a resumed run still keeps its transcript.</summary>
    public bool RetainTranscript { get; init; }

    /// <summary>Kept from <see cref="AgentRunRequest.ReasoningEffortOverride"/> so a resumed run keeps the same effort.</summary>
    public Microsoft.Extensions.AI.ReasoningEffort? ReasoningEffortOverride { get; init; }

    /// <summary>Kept from <see cref="AgentRunRequest.AdvisorModel"/> so a resumed run keeps the advisor.</summary>
    public string? AdvisorModel { get; init; }

    /// <summary>Kept from <see cref="AgentRunRequest.AdvisorMaxUses"/>.</summary>
    public int? AdvisorMaxUses { get; init; }

    /// <summary>Consultations the run has made, counted against <see cref="AdvisorMaxUses"/>.</summary>
    public int AdvisorUses { get; init; }

    /// <summary>The part of <see cref="AdvisorUses"/> made before the current turn.</summary>
    public int AdvisorUsesBeforeTurn { get; init; }

    /// <summary>The question the run waits on, with its response once recorded; null when it asked none.</summary>
    public PendingUserQuestion? UserQuestion { get; init; }

    /// <summary>
    /// The other delegated children of the same round that the run also waits on, besides <see cref="WaitingForDelegation"/>, in the
    /// order their calls were asked. A round whose delegations ran together can leave several children paused for a decision; the
    /// results of the siblings that already finished are in <see cref="CompletedCalls"/>, so none of them runs again. Null or empty
    /// when the run waits on at most one child.
    /// </summary>
    public IReadOnlyList<ToolCallDelegationWait>? SiblingDelegations { get; init; }

    /// <summary>Every delegated child the run waits on, <see cref="WaitingForDelegation"/> first, in the order the calls were asked.</summary>
    public IReadOnlyList<ToolCallDelegationWait> AllDelegationWaits()
        => WaitingForDelegation is null
            ? []
            : [WaitingForDelegation, .. SiblingDelegations ?? []];
}

/// <summary>The counters of a <see cref="RootRunBudget"/> at one moment, stored in a <see cref="ToolCallCheckpoint"/>.</summary>
/// <param name="ToolCalls">Tool calls made by the delegation tree.</param>
/// <param name="Iterations">Model iterations used by the tree.</param>
/// <param name="PaidToolCalls">Calls of paid tools made by the tree.</param>
/// <param name="CostUsd">Cost in USD recorded by the tree.</param>
public sealed record RootRunBudgetSnapshot(int ToolCalls, int Iterations, int PaidToolCalls, decimal CostUsd)
{
    /// <summary>Times the delegation tree asked the user a question.</summary>
    public int UserQuestions { get; init; }
}

/// <summary>
/// The delegation call a paused run is waiting on: the call's id in the paused round and the
/// delegated child run whose approval holds it. The paused run resumes with the child's result
/// once that child has finished.
/// </summary>
/// <param name="CallId">Id of the delegation call in the paused round.</param>
/// <param name="ChildRunId">The child run whose approval holds it.</param>
public sealed record ToolCallDelegationWait(string CallId, AgentRunId ChildRunId);

/// <summary>One tool call of a paused round.</summary>
/// <param name="CallId">Id the model gave the call.</param>
/// <param name="ToolName">The tool called.</param>
/// <param name="ArgumentsJson">The arguments as JSON, exactly as the model produced them.</param>
public sealed record ToolCallCheckpointEntry(
    string CallId,
    string ToolName,
    string ArgumentsJson);

/// <summary>The result of one tool call that finished before the pause.</summary>
/// <param name="CallId">Id of the call.</param>
/// <param name="ToolName">The tool called.</param>
/// <param name="Response">The text sent back to the model.</param>
/// <param name="IsError">True when the call failed and the response is the error text.</param>
/// <param name="Rejected">True when a person rejected the call and it never ran.</param>
public sealed record ToolCallCheckpointResult(
    string CallId,
    string ToolName,
    string Response,
    bool IsError,
    bool Rejected = false);
