using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Voice.Domain;

/// <summary>What a streaming transcription session should expect.</summary>
public sealed record StreamingTranscriptionRequest
{
    /// <summary>The spoken language as an ISO 639-1 code (<c>pt</c>); <c>null</c> lets the engine detect it.</summary>
    public string? LanguageCode { get; init; }

    /// <summary>Words or names the engine should expect; <c>null</c> for none.</summary>
    public string? Prompt { get; init; }

    /// <summary>The model for this session; <c>null</c> uses the configured one.</summary>
    public string? ModelId { get; init; }

    /// <summary>Asks for results while the user is still speaking. Turning it off saves processing.</summary>
    public bool PartialResults { get; init; } = true;
}

/// <summary>A result of a streaming transcription. <see cref="ToString"/> leaves the words out.</summary>
/// <param name="Text">
/// The words of the current utterance so far. A partial result replaces the previous partial one; a final result closes the
/// utterance.
/// </param>
/// <param name="IsFinal">True when the text will not change.</param>
public sealed record TranscriptionUpdate(string Text, bool IsFinal)
{
    /// <summary>Where the utterance starts, in seconds from the start of the session.</summary>
    public double? StartSeconds { get; init; }

    /// <summary>Where the text ends, in seconds from the start of the session.</summary>
    public double? EndSeconds { get; init; }

    /// <summary>The language the engine reports, when it does.</summary>
    public string? Language { get; init; }

    /// <summary>How sure the engine is, from 0 to 1; <c>null</c> when it does not say.</summary>
    public double? Confidence { get; init; }

    /// <summary>Metered usage the engine reported with this result.</summary>
    public GenerationUsage? Usage { get; init; }

    /// <inheritdoc />
    public override string ToString() => $"{nameof(TranscriptionUpdate)} {{ IsFinal = {IsFinal}, Characters = {Text.Length} }}";
}

/// <summary>A piece of synthesized audio. The pieces of one call, joined in order, are the whole audio.</summary>
/// <param name="Content">The audio bytes of the piece.</param>
/// <param name="ContentType">The media type of the joined audio; the same on every piece.</param>
public sealed record SpeechAudioChunk(ReadOnlyMemory<byte> Content, string ContentType)
{
    /// <summary>Metered usage the engine reported with this piece.</summary>
    public GenerationUsage? Usage { get; init; }
}
