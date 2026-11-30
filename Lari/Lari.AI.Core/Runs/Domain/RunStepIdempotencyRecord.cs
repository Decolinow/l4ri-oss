namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The record that guards one step of a run from being executed twice.
/// </summary>
/// <param name="RunId">The run.</param>
/// <param name="StepType">Kind of the step.</param>
/// <param name="StepKey">Key that identifies the step within the run and type.</param>
/// <param name="CreatedAt">When the step was begun.</param>
public sealed record RunStepIdempotencyRecord(
    AgentRunId RunId,
    string StepType,
    string StepKey,
    DateTimeOffset CreatedAt)
{
    /// <summary>Whether the step has been completed.</summary>
    public bool Completed { get; init; }
    /// <summary>Whether the completed step ended in an error.</summary>
    public bool IsError { get; init; }
    /// <summary>The response stored for the completed step. Empty until it completes.</summary>
    public string Response { get; init; } = string.Empty;
    /// <summary>When the step was completed; <c>null</c> until then.</summary>
    public DateTimeOffset? CompletedAt { get; init; }
}
