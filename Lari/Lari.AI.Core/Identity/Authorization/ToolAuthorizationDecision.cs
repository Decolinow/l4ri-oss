namespace Lari.AI.Core.Identity.Authorization;

/// <summary>
/// The decision on whether a tool call may proceed.
/// </summary>
/// <param name="IsAllowed">Whether the call is allowed.</param>
/// <param name="Reason">Why the call was denied; <c>null</c> when allowed.</param>
public sealed record ToolAuthorizationDecision(
    bool IsAllowed,
    string? Reason = null)
{
    /// <summary>An allowing decision.</summary>
    public static ToolAuthorizationDecision Allowed() => new(true);
    /// <summary>A denying decision with the given <paramref name="reason"/>.</summary>
    public static ToolAuthorizationDecision Denied(string reason) => new(false, reason);
}
