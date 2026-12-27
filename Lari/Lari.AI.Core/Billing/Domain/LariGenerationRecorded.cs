namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Event published when a tool generated media (an image, speech, a video and so on) and its cost was recorded.
/// </summary>
/// <param name="Kind">The kind of media.</param>
/// <param name="Provider">The provider that generated it.</param>
/// <param name="ModelId">The model, when it is known.</param>
/// <param name="EstimatedCost">Estimated cost; <c>null</c> when no price was known.</param>
/// <param name="Currency">Currency of the cost; <c>null</c> with no cost.</param>
public sealed record LariGenerationRecorded(
    string Kind,
    string Provider,
    string? ModelId,
    decimal? EstimatedCost = null,
    string? Currency = null);
