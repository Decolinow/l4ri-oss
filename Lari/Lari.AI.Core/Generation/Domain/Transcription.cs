namespace Lari.AI.Core.Generation.Domain;

/// <summary>A request to turn speech into text.</summary>
/// <param name="Audio">The audio file bytes.</param>
/// <param name="ContentType">The media type of the audio (<c>audio/mpeg</c>, <c>audio/wav</c>, ...).</param>
/// <param name="FileName">A file name to send with the audio; some providers read the format from its extension.</param>
/// <param name="Language">The spoken language as an ISO 639-1 code (<c>pt</c>); <c>null</c> lets the provider detect it.</param>
/// <param name="Prompt">Words or names the provider should expect; <c>null</c> for none.</param>
/// <param name="ModelId">The model for this call; <c>null</c> uses the configured one.</param>
public sealed record TranscriptionRequest(
    byte[] Audio,
    string ContentType,
    string? FileName = null,
    string? Language = null,
    string? Prompt = null,
    string? ModelId = null);

/// <summary>One timed piece of a transcription.</summary>
/// <param name="StartSeconds">Where the piece starts, in seconds from the start of the audio.</param>
/// <param name="EndSeconds">Where the piece ends.</param>
/// <param name="Text">The words of the piece.</param>
public sealed record TranscriptionSegment(double StartSeconds, double EndSeconds, string Text);

/// <summary>The text of one transcription call.</summary>
/// <param name="Text">The whole text.</param>
/// <param name="Segments">The timed pieces; empty when the provider gave none.</param>
/// <param name="ProviderName">The provider that transcribed.</param>
/// <param name="ModelId">The model that transcribed.</param>
/// <param name="Language">The language the provider reports, when it does.</param>
/// <param name="DurationSeconds">The length of the audio the provider reports, when it does; it is what the call is billed on.</param>
/// <param name="ProviderRequestId">The provider's identifier of the call.</param>
/// <param name="Usage">Metered usage the provider reported.</param>
public sealed record TranscriptionResult(
    string Text,
    IReadOnlyList<TranscriptionSegment> Segments,
    string ProviderName,
    string? ModelId = null,
    string? Language = null,
    double? DurationSeconds = null,
    string? ProviderRequestId = null,
    GenerationUsage? Usage = null);
