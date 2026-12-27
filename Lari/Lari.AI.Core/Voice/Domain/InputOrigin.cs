namespace Lari.AI.Core.Voice.Domain;

/// <summary>
/// How the text of a message reached the platform. It drives the rule that a spoken answer never approves an action, and it is
/// what the audit records. It does not change how the text is checked: a transcript passes the same guardrails as typed text.
/// </summary>
public enum InputOrigin
{
    /// <summary>The user typed it. The default.</summary>
    Typed = 0,

    /// <summary>
    /// Transcribed from speech recorded in the application, whether sent as a voice message or said in conversation mode, and
    /// whether or not the user corrected the text before sending.
    /// </summary>
    VoiceTranscript = 1,

    /// <summary>Transcribed from a voice note or audio file that arrived through a messaging channel.</summary>
    ChannelVoiceNote = 2,

    /// <summary>Spoken to an Alexa device and transcribed by Amazon.</summary>
    AlexaVoice = 3
}

/// <summary>Questions about an <see cref="InputOrigin"/>.</summary>
public static class InputOriginExtensions
{
    /// <summary>
    /// True when the text came from audio, so it must never count as an approval. Anything that is not
    /// <see cref="InputOrigin.Typed"/> is treated as audio, so an origin added later is refused until decided otherwise.
    /// </summary>
    public static bool IsVoice(this InputOrigin origin) => origin != InputOrigin.Typed;

    /// <summary>
    /// The origin of a message that names the recording it came from: a claim of typed text is raised to
    /// <see cref="InputOrigin.VoiceTranscript"/>. A voice claim is kept as it is.
    /// </summary>
    public static InputOrigin WithAudio(this InputOrigin claimed, string? voiceAudioId)
        => claimed == InputOrigin.Typed && !string.IsNullOrWhiteSpace(voiceAudioId) ? InputOrigin.VoiceTranscript : claimed;
}
