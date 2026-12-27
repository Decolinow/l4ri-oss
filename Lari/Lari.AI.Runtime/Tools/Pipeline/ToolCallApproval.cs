namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>A human decision already taken for one tool call.</summary>
public sealed record ToolCallApproval(bool Approved, string? Reason, string? DecidedBy)
{
    /// <summary>The statements the person made, for a tool that declares them.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; init; }

    /// <summary>The hash of the terms the person was shown.</summary>
    public string? TermsHash { get; init; }
}
