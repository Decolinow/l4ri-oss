namespace Lari.AI.Core.Voice.Domain;

/// <summary>A reply to read aloud.</summary>
/// <param name="TenantId">The tenant of the user.</param>
/// <param name="UserId">The user who listens.</param>
/// <param name="Text">
/// The final reply text, already passed by the output guardrails. Markdown is accepted; what cannot be spoken (code, tables,
/// links, identifiers) is replaced or left out by the service. Never tool arguments or secrets.
/// </param>
public sealed record VoiceReplyRequest(string TenantId, string UserId, string Text)
{
    /// <summary>The voice instead of the user's preference; <c>null</c> keeps the preference.</summary>
    public string? VoiceId { get; init; }

    /// <summary>The language instead of the user's preference, as a BCP 47 tag; <c>null</c> keeps the preference.</summary>
    public string? Language { get; init; }

    /// <summary>The speaking rate instead of the user's preference; <c>null</c> keeps the preference.</summary>
    public double? Speed { get; init; }

    /// <summary>The chat session of the reply; <c>null</c> for none.</summary>
    public string? SessionId { get; init; }

    /// <summary>The audio format asked of the engine (<c>opus</c>, <c>wav</c>, ...); <c>null</c> keeps its default.</summary>
    public string? OutputFormat { get; init; }

    /// <summary>
    /// Speaks everything in one segment, for a channel that sends one audio message. The text spoken is then also limited to
    /// <see cref="SingleAudioMaxCharacters"/>.
    /// </summary>
    public bool SingleAudio { get; init; }

    /// <summary>The most characters one engine call takes.</summary>
    public const int SingleAudioMaxCharacters = 3000;

    /// <inheritdoc />
    public override string ToString() => $"{nameof(VoiceReplyRequest)} {{ Characters = {Text.Length} }}";
}

/// <summary>One spoken sentence of a reply.</summary>
/// <param name="Index">The position of the sentence, from 0.</param>
/// <param name="Text">The words that were spoken.</param>
/// <param name="Audio">The audio of the sentence, playable on its own.</param>
/// <param name="ContentType">The media type of the audio.</param>
/// <param name="Engine">The provider module that synthesized.</param>
/// <param name="ProcessedLocally">True when the text did not leave the installation.</param>
public sealed record VoiceReplySegment(
    int Index,
    string Text,
    ReadOnlyMemory<byte> Audio,
    string ContentType,
    string Engine,
    bool ProcessedLocally)
{
    /// <summary>True on the last sentence that will be spoken.</summary>
    public bool IsLast { get; init; }

    /// <summary>True when part of the reply is over the spoken text limit and stays only as text; say so to the user.</summary>
    public bool RestNotRead { get; init; }

    /// <inheritdoc />
    public override string ToString() => $"{nameof(VoiceReplySegment)} {{ Index = {Index}, Bytes = {Audio.Length}, Engine = {Engine} }}";
}
