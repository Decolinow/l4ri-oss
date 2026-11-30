using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// The context of one tool call: what is called, with which arguments, in which run and for whom.
/// </summary>
/// <param name="ToolUseId">Identifier of the call, unique within the run.</param>
/// <param name="ToolName">Name of the tool.</param>
/// <param name="Arguments">The arguments as JSON text.</param>
/// <param name="RunId">The run that makes the call.</param>
/// <param name="TenantId">The tenant of the run.</param>
public sealed record ToolInvocationContext(
    string ToolUseId,
    string ToolName,
    string Arguments,
    AgentRunId RunId,
    string TenantId)
{
    /// <summary>The user on whose behalf the run executes. Empty when none.</summary>
    public string UserId { get; init; } = string.Empty;
    /// <summary>The chat session of the run. Empty when none.</summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>
    /// The session whose workspace the file tools open, when it is not <see cref="SessionId"/>. A delegated child run has no
    /// chat session of its own, and this lets it read the files the parent's session holds (for example a long chat message
    /// that was saved as a file) without receiving the parent's history. Null means <see cref="SessionId"/>.
    /// </summary>
    public string? WorkspaceSessionId { get; init; }

    /// <summary>The root run of the delegation tree this call belongs to; <c>null</c> outside delegation.</summary>
    public AgentRunId? RootRunId { get; init; }

    /// <summary>Whether a human approval for this call has been granted.</summary>
    public bool ApprovalGranted { get; init; }

    /// <summary>
    /// True when the call is a step of a deterministic tool plan. A delegated child run started for such a step
    /// is itself deterministic, so the plan keeps working through <c>agent_*</c> delegation; any other call
    /// starts its child in <c>Auto</c> mode, which never reads a tool plan from the input.
    /// </summary>
    public bool FromDeterministicPlan { get; init; }

    /// <summary>
    /// The person who approved this call when <see cref="ApprovalGranted"/> is set. Tools that keep their own
    /// approval records use it as the approver, so the approver is never inferred from the requester.
    /// </summary>
    public string? ApprovedBy { get; init; }

    /// <summary>
    /// Name of the chat client of the parent run, set for calls made by a delegated child run; <c>null</c> otherwise.
    /// </summary>
    public string? ParentChatClientName { get; init; }
    /// <summary>
    /// Model of the parent run, set for calls made by a delegated child run; <c>null</c> otherwise.
    /// </summary>
    public string? ParentModelId { get; init; }
}

/// <summary>
/// The result of a tool call.
/// </summary>
/// <param name="ToolUseId">Identifier of the call this answers.</param>
/// <param name="Response">The text returned to the model. For an error it is the message.</param>
/// <param name="IsError">Whether the call failed.</param>
/// <param name="IsParallel">Whether the call ran in parallel with other calls.</param>
/// <param name="ToolName">Name of the tool; <c>null</c> when not recorded.</param>
public sealed record ToolInvocationResult(
    string ToolUseId,
    string Response,
    bool IsError = false,
    bool IsParallel = false,
    string? ToolName = null)
{
    /// <summary>A stable code for an error result (see <see cref="ToolErrorCodes"/>); <c>null</c> for a success or an uncoded error.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>True when the same call may succeed later, for example after a timeout or a rate limit.</summary>
    public bool IsRetryable { get; init; }

    /// <summary>Structured data the tool returned next to its text (for example an MCP <c>structuredContent</c>); the text for the model is <see cref="Response"/>.</summary>
    public string? StructuredContentJson { get; init; }
}

/// <summary>The values of <see cref="ToolInvocationResult.ErrorCode"/>.</summary>
public static class ToolErrorCodes
{
    /// <summary>The tool is not visible to the caller.</summary>
    public const string NotVisible = "tool_not_visible";
    /// <summary>The arguments are missing or invalid.</summary>
    public const string InvalidArguments = "invalid_arguments";
    /// <summary>The caller is not authorized to call the tool.</summary>
    public const string Denied = "authorization_denied";
    /// <summary>The call needs an approval that has not been granted.</summary>
    public const string ApprovalRequired = "approval_required";
    /// <summary>The approval was rejected.</summary>
    public const string ApprovalRejected = "approval_rejected";
    /// <summary>The tool's concurrency or rate limit was reached.</summary>
    public const string Limited = "rate_limited";
    /// <summary>The call ran longer than its timeout.</summary>
    public const string Timeout = "timeout";
    /// <summary>The tool reported an error.</summary>
    public const string ToolError = "tool_error";
    /// <summary>The tool failed unexpectedly.</summary>
    public const string ToolFailed = "tool_failed";
    /// <summary>The tool or the thing it addresses does not exist.</summary>
    public const string NotFound = "not_found";
    /// <summary>The tool refused access to the thing it addresses.</summary>
    public const string AccessDenied = "access_denied";
}
