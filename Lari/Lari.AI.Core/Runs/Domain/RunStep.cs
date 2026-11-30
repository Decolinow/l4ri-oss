namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// One recorded step of a run.
/// </summary>
/// <param name="Id">Identifier of the step.</param>
/// <param name="Sequence">Position of the step in the run.</param>
/// <param name="StepType">Kind of the step.</param>
/// <param name="Payload">The step content as text, usually JSON.</param>
/// <param name="Timestamp">When the step was recorded.</param>
public sealed record RunStep(
    Guid Id,
    int Sequence,
    string StepType,
    string Payload,
    DateTimeOffset Timestamp)
{
}
