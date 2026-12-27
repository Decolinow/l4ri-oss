namespace Lari.AI.Core.Runs.Domain;

/// <summary>A person's decision on the tool call a run is paused on.</summary>
/// <param name="Approved">Whether the call may run.</param>
/// <param name="DecidedBy">Who decided.</param>
public sealed record ToolCallDecision(bool Approved, string DecidedBy)
{
    /// <summary>Why the call was refused; null when no reason was given.</summary>
    public string? Reason { get; init; }

    /// <summary>The statements accepted with an approval; null when the call needs none.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; init; }
}
