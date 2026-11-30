namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>A human decision already taken for one tool call.</summary>
public sealed record ToolCallApproval(bool Approved, string? Reason, string? DecidedBy);
