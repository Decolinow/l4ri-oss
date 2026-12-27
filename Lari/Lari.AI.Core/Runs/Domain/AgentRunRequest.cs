using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// How a run decides what to do: by asking a model, or by following an explicit tool plan.
/// </summary>
public enum AgentRunExecutionMode
{
    /// <summary>
    /// The runtime decides: a resolved model client means the model loop, otherwise the
    /// deterministic loop. The input is never read as a tool plan in this mode; a plan
    /// (<c>tool-seq:</c> or <c>tool-parallel:</c>) is honoured only with <see cref="Deterministic"/>.
    /// The default.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Ask the model, whatever the input looks like. Fails the run when no chat
    /// client resolves rather than quietly falling back — a deployment that asked for reasoning and
    /// silently got a script would report an investigation that never happened.
    /// </summary>
    Model = 1,

    /// <summary>
    /// Follow the explicit tool plan in the input, ignoring any configured model client. The only mode
    /// that reads a plan, so only a trusted caller should set it.
    /// </summary>
    Deterministic = 2
}

/// <summary>
/// A request to run an agent.
/// </summary>
/// <param name="AgentId">The agent to run.</param>
/// <param name="Input">The input text of the run.</param>
public sealed record AgentRunRequest(
    AgentId AgentId,
    string Input)
{
    /// <summary>
    /// Which execution path this run takes.
    ///
    /// This exists because the mode used to be inferred from the *shape of the input string*: a
    /// <c>tool-seq:</c> prefix suppressed the model loop even when a chat client was configured, so
    /// any user who could send text could choose the tools to run. Execution mode now expresses that
    /// intent independently from the input's serialized shape.
    /// </summary>
    public AgentRunExecutionMode ExecutionMode { get; init; } = AgentRunExecutionMode.Auto;

    /// <summary>
    /// The draft to run instead of the saved agent (see <see cref="AgentDraftVersions"/>); any other value is ignored.
    /// </summary>
    public AgentVersionId? VersionId { get; init; }

    /// <summary>
    /// The channel that asks for the run (see <c>AgentChannels</c>); an agent turned off for it refuses the run. Null for a run no
    /// channel asks for (a delegation, a plan, a job) or one whose entry point already checked it.
    /// </summary>
    public string? Channel { get; init; }

    /// <summary>
    /// How the text of <see cref="Input"/> reached the platform; typed by default. Text that came from audio never counts as an
    /// approval and is otherwise treated like typed text.
    /// </summary>
    public InputOrigin InputOrigin { get; init; } = InputOrigin.Typed;

    /// <summary>The media id of the recording <see cref="Input"/> was transcribed from; null when it was typed or the audio was not kept.</summary>
    public string? VoiceAudioId { get; init; }

    /// <summary>
    /// What the model reads ahead of <see cref="Input"/> in this turn, written by the host and never by the person. It is kept in the conversation
    /// for the model and hidden from the person: the history, the run preview and the trace show <see cref="Input"/> alone.
    /// </summary>
    public string? ModelContext { get; init; }

    /// <summary>
    /// The text the run history preview (<see cref="AgentRun.InputPreview"/>) is taken from, when it is not <see cref="Input"/>. Set for a delegated child
    /// run to the task as the delegating model wrote it, so a host that wraps the input of a child (see <c>IDelegationInputFormatter</c>) does not put its
    /// wrapper in the list row and in the text filter. Null: the preview comes from <see cref="Input"/>.
    /// </summary>
    public string? InputPreviewSource { get; init; }

    /// <summary>
    /// True when the model calls of this run may go through the provider's batch processing, which answers within up to 24 hours. An
    /// adapter that supports it (Anthropic) submits each call as a batch and reports the batch tier, priced at the catalog's batch
    /// price; any other adapter sends the call as usual and it is priced as usual. False (the default) never batches.
    /// </summary>
    public bool BatchProcessing { get; init; }

    /// <summary>
    /// Set for a delegated child that may be continued later: when it ends, its model transcript is kept on its run, within
    /// <c>MaxPausedTranscriptBytes</c>.
    /// </summary>
    public bool RetainTranscript { get; init; }

    /// <summary>
    /// The finished delegated child this run carries on from: it starts with that run's kept transcript and <see cref="Input"/>
    /// as the next message. Accepted only for a run of the same agent, user and parent run.
    /// </summary>
    public AgentRunId? ContinuesRunId { get; init; }

    /// <summary>
    /// With <see cref="ContinuesRunId"/>: only what that run did up to this event sequence is carried on; what came after is done
    /// again.
    /// </summary>
    public long? ContinuesFromSequence { get; init; }

    /// <summary>Reasoning effort for this run instead of the agent's own; <c>null</c> keeps the agent's.</summary>
    public Microsoft.Extensions.AI.ReasoningEffort? ReasoningEffortOverride { get; init; }

    /// <summary>
    /// A stronger model the run's model may consult in the middle of a turn (the provider's advisor tool); <c>null</c>, the default,
    /// offers none. Its tokens are priced at its own model's price.
    /// </summary>
    public string? AdvisorModel { get; init; }

    /// <summary>
    /// The most consultations of <see cref="AdvisorModel"/> in the whole run; <c>null</c> is
    /// <see cref="Providers.Domain.ChatRequestOptions.AdvisorDefaultMaxUses"/>. Fewer are offered when the run's cost ceiling cannot pay them.
    /// </summary>
    public int? AdvisorMaxUses { get; init; }

    /// <summary>Identifier to give the run; <c>null</c> lets the runtime generate one.</summary>
    public Guid? RunId { get; init; }
    /// <summary>The chat session the run belongs to; <c>null</c> for a run without a session.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// The session whose workspace this run's file tools open when it has no <see cref="SessionId"/> of its own. Set for a
    /// delegated child run to the session of the run it descends from, so the child can read the files that session holds;
    /// the child still receives no chat history. Null for a top-level run.
    /// </summary>
    public string? WorkspaceSessionId { get; init; }
    /// <summary>The tenant that owns the run.</summary>
    public required string TenantId { get; init; }
    /// <summary>The user who starts the run. Empty when there is none.</summary>
    public string UserId { get; init; } = string.Empty;

    /// <summary>
    /// Set only for a delegated child run: the run at the top
    /// of the delegation chain, shared by every descendant for event
    /// correlation. Null for a top-level run.
    /// </summary>
    public AgentRunId? RootRunId { get; init; }

    /// <summary>The run that delegated to this one. Null for a top-level run.</summary>
    public AgentRunId? ParentRunId { get; init; }

    /// <summary>File ids attached by the caller for an external CLI agent; see <see cref="AgentRun.AttachmentFileIds"/>.</summary>
    public IReadOnlyList<string> AttachmentFileIds { get; init; } = [];

    /// <summary>The media the caller attached by id; see <see cref="AgentRun.MediaReferences"/>. A native agent is told about them in a short text block.</summary>
    public IReadOnlyList<Lari.AI.Core.UserMedia.Domain.MediaReference> MediaReferences { get; init; } = [];

    /// <summary>
    /// Set only by a host whose user can answer a question while the run waits (the web chat does when its client says so). When
    /// false, the default, the <c>ask_user_question</c> tool is not offered to the model, so a run without anyone watching cannot
    /// get stuck.
    /// </summary>
    public bool AllowsUserQuestions { get; init; }

    /// <summary>How many delegation hops separate this run from the root. Zero for a top-level run.</summary>
    public int DelegationDepth { get; init; }

    /// <summary>
    /// Agent IDs of every ancestor run in the delegation chain, root first.
    /// Used to reject delegation cycles before executing the child.
    /// </summary>
    public IReadOnlyList<AgentId> DelegationChain { get; init; } = Array.Empty<AgentId>();

    /// <summary>
    /// Provider settings inherited by a delegated child when the child does
    /// not define its own provider. Module-seeded specialists intentionally
    /// leave these values empty so they can run with whichever provider the
    /// delegating agent is using.
    /// </summary>
    public string? ParentChatClientName { get; init; }
    /// <summary>
    /// Model to use when a delegated child has none of its own; see <see cref="ParentChatClientName"/>.
    /// </summary>
    public string? ParentModelId { get; init; }

    /// <summary>
    /// Explicit provider override for a top-level caller. This is separate
    /// from <see cref="ParentChatClientName"/> because there is no parent run
    /// on a root investigation, while the caller still needs to select the
    /// tenant-aware chat client explicitly.
    /// </summary>
    public string? ChatClientNameOverride { get; init; }

    /// <summary>Explicit model override paired with <see cref="ChatClientNameOverride"/>.</summary>
    public string? ModelIdOverride { get; init; }

    /// <summary>
    /// The brand this run (and every run it delegates to) is pinned to. The host sets it, from the chat session or its own
    /// request, and the runtime hands it to every tool call as <c>ToolInvocationContext.BrandId</c>, so a tool can enforce
    /// it without trusting a brand id the model typed. Stored with the run, so it survives an approval pause. <c>null</c>: no brand.
    /// </summary>
    public string? BrandId { get; init; }

    /// <summary>The channel of <see cref="BrandId"/> this run is pinned to; see <see cref="BrandId"/>. <c>null</c>: none.</summary>
    public string? ChannelId { get; init; }

    /// <summary>The permission ceiling of the caller, set by the host from the request's claims and never by the model
    /// (<see cref="Lari.AI.Core.Identity.Domain.PermissionCeilings"/>). Stored with the run; delegated runs inherit it. <c>null</c>: none.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }

    /// <summary>
    /// Every call that is not read-only asks for approval, whatever the tool says: set for a run repeated from a step. Stored with
    /// the run and inherited by the runs it delegates to; a continuation never clears it. Only agents that run on the Lari runtime
    /// start under it.
    /// </summary>
    public bool RequireApprovalForChanges { get; init; }

    /// <summary>
    /// Tools that may change things without the approval <see cref="RequireApprovalForChanges"/> adds. A tool that needs approval
    /// itself, or that a check sends to a person, still does. Not stored with the run: a resumed run asks again.
    /// </summary>
    public IReadOnlyList<string>? ChangeToolsWithoutApproval { get; init; }

    /// <summary>
    /// The counters shared by the whole delegation tree of one root run (tool calls, iterations, paid calls, cost). The runtime
    /// creates it for a root run and passes it to every child it starts; a caller leaves it <c>null</c>. It lives in memory, so a
    /// tree that pauses for an approval and continues on another node restarts the tree-wide counts, while each run keeps its own.
    /// </summary>
    public RootRunBudget? RootBudget { get; init; }

    /// <summary>Optional per-run sampling temperature override (0 to 2); <c>null</c> keeps the agent definition value.</summary>
    public float? TemperatureOverride { get; init; }
}
