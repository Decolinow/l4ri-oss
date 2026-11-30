using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The stored record of one agent run: who runs what, its state and the data needed to resume it. A worker that holds the run lease
/// records heartbeats and the outcome under a fencing token (<see cref="FencingToken"/>), so a stale worker cannot overwrite a newer one.
/// </summary>
/// <param name="Id">The run id.</param>
/// <param name="AgentId">The agent that runs.</param>
/// <param name="VersionId">The agent version the run was accepted with.</param>
/// <param name="State">The current state.</param>
/// <param name="Input">The user input, in the form the model receives (a large message is replaced by its notice).</param>
/// <param name="TenantId">The owning tenant. Every read and write is scoped by it.</param>
/// <param name="CreatedAt">When the run was created (UTC).</param>
public sealed record AgentRun(
    AgentRunId Id,
    AgentId AgentId,
    AgentVersionId VersionId,
    AgentRunState State,
    string Input,
    string TenantId,
    DateTimeOffset CreatedAt)
{
    /// <summary>The longest agent name kept on a run; a longer name is cut.</summary>
    public const int AgentNameMaxLength = 120;

    /// <summary>How many characters of the user message the run keeps for the history search and the list summary.</summary>
    public const int InputPreviewMaxLength = 200;

    /// <summary>
    /// The name of the agent when the run was created, so the run history still shows a name after the agent was deleted
    /// (see <c>AgentLabelResolver</c>). Null for a run created before the field existed: it shows as an unknown agent.
    /// Written once at creation (delegated children carry their own agent's name), never rewritten.
    /// </summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// The first <see cref="InputPreviewMaxLength"/> characters of the plain user message (white space collapsed), written at creation.
    /// The text search of the run history matches this field only.
    /// </summary>
    public string? InputPreview { get; init; }

    /// <summary>
    /// True once the run asked for a tool-call approval (the store sets it when it saves a checkpoint that waits for or holds a decision),
    /// and it stays true after the checkpoint is cleared, so the run history can flag a run that went through an approval.
    /// </summary>
    public bool HadApproval { get; init; }

    /// <summary>The chat session the run belongs to; null for a one-off run and for a delegated child.</summary>
    public string? SessionId { get; init; }

    /// <summary>The user the run acts for; empty for a run started by the system.</summary>
    public string UserId { get; init; } = string.Empty;

    /// <summary>When execution began; null while the run is queued.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the run reached a terminal state; null while it is active.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>The failure message of a failed run; null otherwise.</summary>
    public string? ErrorMessage { get; init; }
    /// <summary>
    /// Settings resolved when the run was accepted. These make a continuation
    /// deterministic after a restart or when a delegated specialist has no
    /// provider of its own.
    /// </summary>
    public AgentRunExecutionMode ExecutionMode { get; init; } = AgentRunExecutionMode.Auto;

    /// <summary>The chat client (provider module) that was resolved when the run was accepted; null when the host default applies.</summary>
    public string? ResolvedChatClientName { get; init; }

    /// <summary>The model id resolved with <see cref="ResolvedChatClientName"/>.</summary>
    public string? ResolvedModelId { get; init; }

    /// <summary>The paused tool-call round, present while the run waits for an approval or a delegation; null otherwise.</summary>
    public ToolCallCheckpoint? ToolCallCheckpoint { get; init; }

    /// <summary>
    /// Ids of files (in <c>IAgentFileStore</c>) the caller attached to an external CLI agent run. Each was authorized for the
    /// caller when the run was accepted and is authorized again when it is copied into the attempt's workspace.
    /// </summary>
    public IReadOnlyList<string> AttachmentFileIds { get; init; } = [];

    /// <summary>The run that delegated to this one. Null for a top-level run.</summary>
    public AgentRunId? ParentRunId { get; init; }

    /// <summary>The top-level run of the delegation tree this run belongs to. Null for a top-level run.</summary>
    public AgentRunId? RootRunId { get; init; }

    /// <summary>How many delegation hops separate this run from the root. Zero for a top-level run.</summary>
    public int DelegationDepth { get; init; }

    /// <summary>Agent ids from the root run's agent down to this run's agent. Empty for a top-level run.</summary>
    public IReadOnlyList<AgentId> DelegationChain { get; init; } = [];

    /// <summary>Provider settings a delegated child inherited from its parent when its own agent defines none.</summary>
    public string? ParentChatClientName { get; init; }

    /// <summary>Model paired with <see cref="ParentChatClientName"/>.</summary>
    public string? ParentModelId { get; init; }

    /// <summary>
    /// Last time the worker holding the run's coordination lease confirmed it was alive.
    /// Null for runs that were never processed under a lease.
    /// </summary>
    public DateTimeOffset? LastHeartbeatAt { get; init; }

    /// <summary>
    /// The highest fencing token (lease epoch, see <see cref="RunFencing"/>) a worker has recorded for this run through
    /// <c>IRunStore.TryRecordHeartbeatAsync</c> or <c>IRunStore.TryCompleteAsync</c>. 0 when no fenced worker has
    /// processed the run (and for every run stored before fencing existed).
    /// </summary>
    public long FencingToken { get; init; }
}
