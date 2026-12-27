using System.Text.Json.Serialization;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// What happened in a run. The numeric values are stored with the run history, so a member is only ever appended at the end and never
/// reordered or removed. Terminal types are <see cref="RunCompleted"/>, <see cref="RunFailed"/>, <see cref="RunCancelled"/>,
/// <see cref="BudgetExceeded"/> and <see cref="ContextLimitExceeded"/>; <see cref="ApprovalRequested"/> pauses the run until a decision.
/// </summary>
public enum AgentRunEventType
{
    /// <summary>The run record was created and queued; nothing executed yet.</summary>
    RunCreated,

    /// <summary>Execution began; the run state becomes running.</summary>
    RunStarted,

    /// <summary>The agent began its work, or resumed it after an approval.</summary>
    AgentStarted,

    /// <summary>The runtime started assembling the model input: instructions, history, memory and retrieval.</summary>
    ContextAssemblyStarted,

    /// <summary>Knowledge retrieval for the context finished.</summary>
    RetrievalCompleted,

    /// <summary>A model call started; one per loop iteration.</summary>
    ModelRequestStarted,

    /// <summary>A chunk of the answer text of the model; <c>Data</c> is the text delta.</summary>
    OutputDeltaProduced,

    /// <summary>
    /// A chunk of the model's extended-thinking/reasoning content, streamed
    /// separately from <see cref="OutputDeltaProduced"/>. <c>Data</c> is the
    /// plain reasoning delta text; the provider's opaque signed reasoning
    /// blob (if any) never leaves the server and is not carried here.
    /// </summary>
    ReasoningDeltaProduced,

    /// <summary>The model asked for a tool call; it has not run yet.</summary>
    ToolCallRequested,

    /// <summary>A tool call needs a person to approve it. The run waits (state waiting for approval) until <see cref="ApprovalDecided"/>.</summary>
    ApprovalRequested,

    /// <summary>A tool call started executing.</summary>
    ToolCallStarted,

    /// <summary>A running tool reported progress.</summary>
    ToolCallProgressed,

    /// <summary>A tool call finished, with its result or its error.</summary>
    ToolCallCompleted,

    /// <summary>The agent handed a task to a child agent; the child run is correlated through the root and parent run ids.</summary>
    DelegationStarted,

    /// <summary>The child run ended and its outcome goes back to the parent model.</summary>
    DelegationCompleted,

    /// <summary>Token usage and estimated cost of a model call.</summary>
    UsageRecorded,

    /// <summary>A tool or the run produced an artifact, such as a generated file or image.</summary>
    ArtifactProduced,

    /// <summary>
    /// Terminal: the run finished with an answer. <c>data.output</c> is a copy of the last model answer clipped to 4,000
    /// characters (<c>data.outputCharacters</c> has the full length): a client that needs the whole text reads the chat
    /// message or the <see cref="OutputDeltaProduced"/> events, not this field.
    /// </summary>
    RunCompleted,

    /// <summary>Terminal: the run failed; the message says why.</summary>
    RunFailed,

    /// <summary>Terminal: the run was cancelled, for example on a client request.</summary>
    RunCancelled,

    /// <summary>A tool call was refused by the tool exposure policy; the model is told the tool is not available. Non-terminal.</summary>
    ToolAuthorizationDenied,

    /// <summary>Terminal: a budget stopped the run, which ends in the failed state.</summary>
    BudgetExceeded,

    /// <summary>A budget crossed its alert threshold when the run started. Non-terminal.</summary>
    BudgetAlert,

    /// <summary>
    /// A compaction strategy reduced the assembled message list before a
    /// model call, either proactively (crossed
    /// <c>RuntimeContextBudget.CompactionTriggerRatio</c>) or reactively
    /// (the provider rejected the previous attempt for exceeding its
    /// context window).
    /// </summary>
    ContextCompacted,

    /// <summary>
    /// The provider kept rejecting the assembled prompt for exceeding the
    /// model's context window even after
    /// <c>RuntimeLimits.MaxContextCompactionRetries</c> compaction retries.
    /// The run ends in <c>AgentRunState.Failed</c>.
    /// </summary>
    ContextLimitExceeded,

    /// <summary>
    /// The agent called <c>read_skill</c> and the runtime granted the
    /// skill's tools for the remainder of the run and, in a chat session, of the conversation (a later turn restores them, see
    /// <see cref="SkillRestored"/>). <c>Data</c> carries
    /// <c>{ skillKey, grantedToolNames }</c>. Non-terminal.
    /// </summary>
    SkillActivated,

    /// <summary>
    /// The agent called <c>search_skills</c>. <c>Data</c> carries
    /// <c>{ query, matchedKeys }</c>. Non-terminal.
    /// </summary>
    SkillSearchPerformed,

    /// <summary>
    /// A module's own durable workflow completed one of its stages. <c>Data</c> carries the
    /// module's event type and payload.
    ///
    /// Appended last on purpose: the numeric values of the members above are persisted, so a new
    /// member inserted among them would silently retype stored history.
    ///
    /// A module workflow can emit domain stages without invoking agent tools. Recording those
    /// stages as <see cref="ToolCallCompleted"/> makes the run history and tool counts misleading.
    /// </summary>
    DomainStageCompleted,

    /// <summary>
    /// The sources an external CLI attempt used: references to the knowledge-base passages the runtime itself returned to
    /// the attempt through its bridged retrieval tools (document, chunk, content hash, tool call). They are derived by the
    /// runtime from authorized tool results, never from the model's own claims. Appended last: stored values are numeric.
    /// </summary>
    CitationsRecorded,

    /// <summary>
    /// The files copied into an external CLI attempt's workspace: id, name, workspace path, size and full SHA-256 of what the
    /// attempt can read. Appended last: stored values are numeric.
    /// </summary>
    AttachmentsStaged,

    /// <summary>
    /// A background tool call was recorded as a durable action and its id went back to the model; the run did not wait. <c>Data</c>
    /// carries <c>{ actionId, toolCallId, toolName, status, argumentsSummary, risk, requiresApproval }</c> (a summary, never the raw
    /// arguments). Background action events are appended last: stored values are numeric. They can be published after the run
    /// has ended, because the action outlives it.
    /// </summary>
    BackgroundActionRequested,

    /// <summary>A human approved a background action. <c>Data</c>: <c>{ actionId, toolName, decidedBy, reason }</c>.</summary>
    BackgroundActionApproved,

    /// <summary>A human denied a background action; the tool never runs. <c>Data</c>: <c>{ actionId, toolName, decidedBy, reason }</c>.</summary>
    BackgroundActionRejected,

    /// <summary>An executor started a background action. <c>Data</c>: <c>{ actionId, toolName, attempt }</c>.</summary>
    BackgroundActionStarted,

    /// <summary>A background action finished successfully. <c>Data</c>: <c>{ actionId, toolName, attempts, resultTruncated }</c>.</summary>
    BackgroundActionSucceeded,

    /// <summary>A background action ended in failure. <c>Data</c>: <c>{ actionId, toolName, attempts, error, errorCode }</c>.</summary>
    BackgroundActionFailed,

    /// <summary>A background action was cancelled before it started. <c>Data</c>: <c>{ actionId, toolName, decidedBy, reason }</c>.</summary>
    BackgroundActionCancelled,

    /// <summary>A pending background action expired without a decision. <c>Data</c>: <c>{ actionId, toolName }</c>.</summary>
    BackgroundActionExpired,

    /// <summary>
    /// A hook started running for an event of the run. <c>Data</c>: <c>{ hookName, scope, triggerEventType, actionType, target }</c>
    /// (<c>scope</c> is <c>global</c> or <c>agent</c>; <c>target</c> is a tool name or a command-allowlist id, never command text and
    /// never tool arguments). Hook events are appended last (stored values are numeric) and never trigger hooks themselves.
    /// </summary>
    HookStarted,

    /// <summary>
    /// A hook finished without error. <c>Data</c>: <c>{ hookName, scope, triggerEventType, actionType, target, durationMs, outcome }</c>
    /// with <c>outcome</c> = <c>completed</c>.
    /// </summary>
    HookCompleted,

    /// <summary>
    /// A hook failed, or did not finish before the run was cancelled or the hook time limit passed; the run itself is unaffected.
    /// <c>Data</c>: <c>{ hookName, scope, triggerEventType, actionType, target, durationMs, outcome, error }</c> with <c>outcome</c> =
    /// <c>failed</c> or <c>cancelled</c> and <c>error</c> a short, secret-redacted summary.
    /// </summary>
    HookFailed,

    /// <summary>
    /// A person approved or rejected a tool call the run was waiting on. <c>Data</c>: <c>{ toolCallId, decision, decidedBy, reason }</c>
    /// with <c>decision</c> = <c>approved</c> or <c>rejected</c> (<c>reason</c> only for a rejection). Published on the run's stream
    /// by the replica that took the decision, so every replica and every subscriber sees it and it is part of the run history; it replaces
    /// the former hub-only <c>OnStatusChanged</c> message. Appended last: stored values are numeric. Non-terminal.
    /// </summary>
    ApprovalDecided,

    /// <summary>
    /// A run of a chat session started with skills that earlier turns of the conversation had read with <c>read_skill</c>, or dropped
    /// some of them. Published once, before the first model call, and only when at least one activation was restored or dropped.
    /// <c>Data</c> carries <c>{ restored: [{ skillKey, version, grantedToolNames, unavailableToolNames }], dropped: [{ skillKey, reason }] }</c>;
    /// <c>reason</c> is <c>binding-removed</c>, <c>skill-missing</c>, <c>skill-disabled</c>, <c>version-changed</c> or <c>owner-changed</c>.
    /// Appended last: stored values are numeric.
    /// </summary>
    SkillRestored,

    /// <summary>
    /// The tool of a running background action reported progress (<c>BackgroundActionProgress.ReportAsync</c>). <c>Data</c>:
    /// <c>{ actionId, toolName, percent, message }</c>, where <c>percent</c> (0 to 100) and <c>message</c> are null when the tool gave none.
    /// The executor publishes at most one a second for an action. Appended last: stored values are numeric. Non-terminal.
    /// </summary>
    BackgroundActionProgress,

    /// <summary>
    /// The run asked its user a question and waits (state waiting for input). <c>Data</c>: <c>{ toolCallId, questions, expiresAt }</c>,
    /// each question <c>{ header, question, multiSelect, options: [{ label, description }] }</c>. Appended last: stored values are numeric.
    /// </summary>
    UserQuestionAsked,

    /// <summary>
    /// A pending question was answered, dismissed or expired. <c>Data</c>: <c>{ toolCallId, status }</c>; the answer text is not part of
    /// it (it is the result of the tool call). Appended last: stored values are numeric. Non-terminal.
    /// </summary>
    UserQuestionAnswered,

    /// <summary>
    /// A control signal of a bus subscription, never a run event: the live stream of the run was cut or had events dropped under
    /// pressure (a capped run stream trimmed past the subscriber, deltas shed while the bus was short of memory), so the subscriber
    /// must reload the events it is missing from the durable event store. <c>Sequence</c> is the highest sequence that may be missing from
    /// the live stream. It is yielded by <see cref="Ports.IRunEventBus.SubscribeAsync"/> in place of a gap, is not published, stored or
    /// sent to clients, and a subscriber that has no event store may ignore it. Appended last: stored values are numeric.
    /// </summary>
    HistoryReloadRequired,

    /// <summary>
    /// A tool generated media. <c>Data</c>: <c>{ kind, provider, modelId, estimatedCost, currency }</c>, with a null cost when no price
    /// is known. The cost is in the usage ledger and counts for budgets; it does not count against the cost ceiling of the run.
    /// Appended last: stored values are numeric. Non-terminal.
    /// </summary>
    GenerationRecorded,

    /// <summary>
    /// The answer of the model is held while the safety checks read it, so nothing streams meanwhile. The text follows as one
    /// <see cref="OutputDeltaProduced"/>.
    /// </summary>
    OutputCheckStarted,

    /// <summary>
    /// The final answer was reviewed against the outcome rubric of the agent. <c>Data</c>: <see cref="OutcomeReviewRecorded"/>.
    /// Appended last: stored values are numeric. Non-terminal.
    /// </summary>
    OutcomeEvaluated,
}

/// <summary>One event of a run: the unit of the run stream, the run history and the live chat updates.</summary>
/// <param name="Type">What happened; see <see cref="AgentRunEventType"/> for the shape of <see cref="Data"/> per type.</param>
/// <param name="Message">A short human-readable line. It never carries secrets or raw tool arguments.</param>
/// <param name="Timestamp">When the event was created (UTC).</param>
public sealed record AgentRunEvent(
    AgentRunEventType Type,
    string Message,
    DateTimeOffset Timestamp)
{
    /// <summary>Unique id of the event; a time-ordered GUID.</summary>
    public Guid EventId { get; init; } = Guid.CreateVersion7();
    /// <summary>Version of the event payload contract, for readers of stored history.</summary>
    public int SchemaVersion { get; init; } = 1;
    /// <summary>The run the event belongs to. Empty only on an event that has not been stamped yet.</summary>
    public AgentRunId RunId { get; init; } = new AgentRunId(Guid.Empty);
    /// <summary>The run at the top of the delegation chain; null for a top-level run. Shared by every descendant for correlation.</summary>
    public AgentRunId? RootRunId { get; init; }
    /// <summary>The run that delegated to this one; null for a top-level run.</summary>
    public AgentRunId? ParentRunId { get; init; }
    /// <summary>
    /// Identifies the nested run when this event is projected onto its root
    /// run stream for live chat clients. Null for native root-run events.
    /// </summary>
    public AgentRunId? SourceRunId { get; init; }
    /// <summary>The name of the agent that produced the event.</summary>
    public string? AgentName { get; init; }
    /// <summary>The tenant that owns the run. Every read of the history is scoped by it.</summary>
    public string TenantId { get; init; } = string.Empty;

    /// <summary>
    /// The chat session this run belongs to, when it has one (mirrors
    /// AgentRunRequest.SessionId). Null on a delegated child run's own
    /// native publish (delegation deliberately omits SessionId on the
    /// child request, see ExecuteDelegationAsync) -- stamped from the
    /// root run's context once PublishEventAsync republishes the
    /// projected copy on the root run's stream. Lets
    /// IAgentRunEventStore.GetBySessionAsync reconstruct a session's full
    /// execution history without a second lookup against IRunStore.
    /// </summary>
    public string? SessionId { get; init; }
    /// <summary>
    /// Position of the event in its run, strictly increasing and unique per run (see <see cref="Ports.IRunEventSequenceAllocator"/>).
    /// A client that reconnects passes the last sequence it saw to resume the stream without gaps or repeats.
    /// </summary>
    public long Sequence { get; init; }
    /// <summary>The structured payload; its shape depends on <see cref="Type"/> and is described on each type. Null when the message says it all.</summary>
    public object? Data { get; init; }

    /// <summary>
    /// Why the model stopped answering, as the provider reported it: <c>stop</c>, <c>length</c> (the answer was cut at an output or
    /// context limit), <c>tool_calls</c>, <c>content_filter</c> or a value of the provider. Set on
    /// <see cref="AgentRunEventType.UsageRecorded"/> (one per model call) and on the terminal event of a run that ends on the answer
    /// of a model call (<see cref="AgentRunEventType.RunCompleted"/> or <see cref="AgentRunEventType.RunFailed"/>). Null elsewhere,
    /// when the provider reported none, and on events stored before the value existed; a null value is not written to JSON.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinishReason { get; init; }

    /// <summary>
    /// The structured cause of a <see cref="AgentRunEventType.RunFailed"/> event, next to the text in <see cref="Message"/>. Null on
    /// other events and on events stored before the value existed; a null value is not written to JSON.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentRunError? Error { get; init; }
}
