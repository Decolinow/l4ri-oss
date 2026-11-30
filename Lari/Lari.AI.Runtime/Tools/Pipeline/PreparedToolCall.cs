using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// The result of the resolve, validate, authorize, approve and limit stages. <see cref="Message"/> is the text a
/// model or CLI is shown for a call that did not become <see cref="ToolCallStatus.Ready"/>.
/// </summary>
public sealed record PreparedToolCall(
    ToolCallRequest Request,
    ToolCallStatus Status,
    ToolDescriptor? Descriptor,
    string? Message)
{
    /// <summary>
    /// The machine-readable cause: <c>tool_not_visible</c>, <c>tool_descriptor_unavailable</c>, the validation detail,
    /// the authorization reason or the reviewer's reason, depending on <see cref="Status"/>.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>The reviewer of an <see cref="ToolCallStatus.ApprovalRejected"/> call.</summary>
    public string? DecidedBy { get; init; }
}
