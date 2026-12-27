namespace Lari.AI.Core.Voice.Domain;

/// <summary>What a piece of audio is, which decides the limits that apply to it.</summary>
public enum VoiceInputKind
{
    /// <summary>A message recorded in the application.</summary>
    Message = 0,

    /// <summary>One utterance said in conversation mode.</summary>
    ConversationUtterance = 1,

    /// <summary>A voice note or audio file that arrived through a messaging channel.</summary>
    ChannelNote = 2
}

/// <summary>Questions about a <see cref="VoiceInputKind"/>.</summary>
public static class VoiceInputKindExtensions
{
    /// <summary>The origin of a message made from audio of this kind. Never <see cref="InputOrigin.Typed"/>.</summary>
    public static InputOrigin ToInputOrigin(this VoiceInputKind kind)
        => kind == VoiceInputKind.ChannelNote ? InputOrigin.ChannelVoiceNote : InputOrigin.VoiceTranscript;
}

/// <summary>Audio to turn into the text of a message, from any channel.</summary>
/// <param name="TenantId">The tenant of the user.</param>
/// <param name="UserId">The user who spoke.</param>
/// <param name="Audio">The audio file bytes, as received.</param>
/// <param name="ContentType">The media type of the audio (<c>audio/webm;codecs=opus</c>, <c>audio/mp4</c>, <c>audio/ogg</c>, ...).</param>
/// <param name="Kind">What the audio is.</param>
public sealed record VoiceInputRequest(
    string TenantId,
    string UserId,
    byte[] Audio,
    string ContentType,
    VoiceInputKind Kind)
{
    /// <summary>A file name to go with the audio; <c>null</c> for none.</summary>
    public string? FileName { get; init; }

    /// <summary>The spoken language instead of the user's preference, as a BCP 47 tag; <c>null</c> keeps the preference.</summary>
    public string? Language { get; init; }

    /// <summary>The chat session the audio belongs to; <c>null</c> for none.</summary>
    public string? SessionId { get; init; }
}

/// <summary>
/// The text understood from one piece of audio. The transcript is personal data: <see cref="ToString"/> leaves it out.
/// </summary>
/// <param name="Text">What was said; empty when no speech was found.</param>
/// <param name="Origin">The origin to give the message made from this text.</param>
/// <param name="DurationSeconds">The length of the audio.</param>
/// <param name="Engine">The provider module that transcribed.</param>
/// <param name="ProcessedLocally">True when the audio did not leave the installation.</param>
public sealed record VoiceTranscript(
    string Text,
    InputOrigin Origin,
    double DurationSeconds,
    string Engine,
    bool ProcessedLocally)
{
    /// <summary>The model that transcribed, when known.</summary>
    public string? ModelId { get; init; }

    /// <summary>The language the engine reports, when it does.</summary>
    public string? Language { get; init; }

    /// <summary>How sure the engine is, from 0 to 1; <c>null</c> when it does not say.</summary>
    public double? Confidence { get; init; }

    /// <summary>The stored audio in the user's media; <c>null</c> when it was not kept.</summary>
    public string? AudioMediaId { get; init; }

    /// <inheritdoc />
    public override string ToString()
        => $"{nameof(VoiceTranscript)} {{ {Origin}, {DurationSeconds}s, Engine = {Engine}, Characters = {Text.Length} }}";
}

/// <summary>Why audio or speech was refused.</summary>
public enum VoiceRefusalReason
{
    /// <summary>The audio is longer than its kind allows. Limit and actual value are in seconds.</summary>
    AudioTooLong,

    /// <summary>The audio is larger than allowed. Limit and actual value are in bytes.</summary>
    AudioTooLarge,

    /// <summary>The user has no voice minutes left today. Limit and actual value are in minutes.</summary>
    DailyMinutesExhausted,

    /// <summary>The media type is not an accepted audio format.</summary>
    UnsupportedFormat,

    /// <summary>The audio could not be decoded.</summary>
    UnreadableAudio,

    /// <summary>The tenant's voice engine is missing or did not answer.</summary>
    EngineUnavailable
}

/// <summary>A refusal the user is told about, with the numbers needed to say what to do.</summary>
public sealed class VoiceRefusedException : Exception
{
    /// <summary>Why it was refused.</summary>
    public VoiceRefusalReason Reason { get; }

    /// <summary>The limit that was passed, in the unit of <see cref="Reason"/>; <c>null</c> when there is none.</summary>
    public long? Limit { get; init; }

    /// <summary>The value that passed it, in the same unit; <c>null</c> when unknown.</summary>
    public long? Actual { get; init; }

    /// <summary>Creates the exception.</summary>
    public VoiceRefusedException(VoiceRefusalReason reason, string message, Exception? inner = null)
        : base(message, inner)
    {
        Reason = reason;
    }
}
