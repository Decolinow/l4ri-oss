using Lari.AI.Core.Agents.Domain;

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
}
