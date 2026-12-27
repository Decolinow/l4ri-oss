namespace Lari.AI.Core.Voice.Domain;

/// <summary>What the client asks of a conversation mode session.</summary>
public sealed record VoiceConversationOptions
{
    /// <summary>The chat session the conversation belongs to; <c>null</c> for none yet.</summary>
    public string? SessionId { get; init; }

    /// <summary>The spoken language instead of the user's preference, as a BCP 47 tag.</summary>
    public string? Language { get; init; }

    /// <summary>The voice instead of the user's preference.</summary>
    public string? VoiceId { get; init; }

    /// <summary>The speaking rate instead of the user's preference.</summary>
    public double? Speed { get; init; }

    /// <summary>Asks for partial transcripts while the user speaks.</summary>
    public bool PartialResults { get; init; } = true;
}

/// <summary>What a started session tells the client.</summary>
/// <param name="SampleRate">Samples per second of the audio to send: mono, 16-bit little-endian PCM.</param>
/// <param name="MaxChunkBytes">The largest piece of audio one call may carry.</param>
/// <param name="EndOfSpeechSilenceMilliseconds">The silence after which the client ends the utterance.</param>
/// <param name="MaxUtteranceSeconds">The longest utterance.</param>
/// <param name="SessionMinutes">The longest session.</param>
/// <param name="IdleSeconds">The session ends after this long without speech.</param>
/// <param name="PartialResults">Whether partial transcripts will arrive.</param>
public sealed record VoiceConversationInfo(
    int SampleRate,
    int MaxChunkBytes,
    int EndOfSpeechSilenceMilliseconds,
    int MaxUtteranceSeconds,
    int SessionMinutes,
    int IdleSeconds,
    bool PartialResults);

/// <summary>The client methods a conversation session calls, one payload type each.</summary>
public static class VoiceConversationEvents
{
    /// <summary><see cref="VoiceStateEvent"/>.</summary>
    public const string State = "OnState";

    /// <summary><see cref="VoicePartialEvent"/>.</summary>
    public const string Partial = "OnPartial";

    /// <summary><see cref="VoiceFinalEvent"/>.</summary>
    public const string Final = "OnFinal";

    /// <summary><see cref="VoiceSegmentEvent"/>.</summary>
    public const string Segment = "OnSegment";

    /// <summary><see cref="VoiceReplyFinishedEvent"/>.</summary>
    public const string ReplyFinished = "OnReplyFinished";

    /// <summary><see cref="VoiceApprovalRequiredEvent"/>.</summary>
    public const string ApprovalRequired = "OnApprovalRequired";

    /// <summary><see cref="VoiceTimingEvent"/>.</summary>
    public const string Timing = "OnTiming";

    /// <summary><see cref="VoiceErrorEvent"/>.</summary>
    public const string Error = "OnError";

    /// <summary><see cref="VoiceSessionEndedEvent"/>.</summary>
    public const string SessionEnded = "OnSessionEnded";
}

/// <summary>Where the conversation is.</summary>
/// <param name="State"><c>listening</c>, <c>transcribing</c>, <c>thinking</c> or <c>speaking</c>.</param>
public sealed record VoiceStateEvent(string State);

/// <summary>The words of an utterance so far; replaces the previous partial of the turn.</summary>
/// <param name="TurnId">The turn.</param>
/// <param name="Text">The words.</param>
public sealed record VoicePartialEvent(string TurnId, string Text);

/// <summary>
/// The transcript of an utterance. The client starts the run with this text and <paramref name="Origin"/> as the run's input origin;
/// empty text means no speech was found and no run is started.
/// </summary>
/// <param name="TurnId">The turn.</param>
/// <param name="Text">The words.</param>
/// <param name="Origin">The input origin of the message (<c>VoiceTranscript</c>).</param>
/// <param name="DurationSeconds">The length of the audio.</param>
/// <param name="Engine">The provider module that transcribed.</param>
/// <param name="ProcessedLocally">True when the audio did not leave the installation.</param>
public sealed record VoiceFinalEvent(string TurnId, string Text, InputOrigin Origin, double DurationSeconds, string Engine, bool ProcessedLocally)
{
    /// <summary>The language the engine reports.</summary>
    public string? Language { get; init; }

    /// <summary>How sure the engine is, from 0 to 1.</summary>
    public double? Confidence { get; init; }
}

/// <summary>One spoken sentence of a reply, playable on its own.</summary>
/// <param name="TurnId">The turn, when the client named one.</param>
/// <param name="RunId">The run being read.</param>
/// <param name="Index">Position in the reply, from 0.</param>
/// <param name="Text">The words.</param>
/// <param name="Audio">The audio, base64 on the wire.</param>
/// <param name="ContentType">The media type of the audio.</param>
/// <param name="Engine">The provider module that synthesized.</param>
/// <param name="ProcessedLocally">True when the text did not leave the installation.</param>
public sealed record VoiceSegmentEvent(
    string? TurnId, Guid RunId, int Index, string Text, byte[] Audio, string ContentType, string Engine, bool ProcessedLocally);

/// <summary>No more audio comes for the run.</summary>
/// <param name="TurnId">The turn.</param>
/// <param name="RunId">The run.</param>
/// <param name="Interrupted">True when the reply was stopped before its end.</param>
/// <param name="RestNotRead">True when part of the reply stays only as text because of the spoken text limit.</param>
public sealed record VoiceReplyFinishedEvent(string? TurnId, Guid RunId, bool Interrupted, bool RestNotRead);

/// <summary>The run waits for an approval, which is only given on screen; voice never approves.</summary>
/// <param name="TurnId">The turn.</param>
/// <param name="RunId">The run.</param>
public sealed record VoiceApprovalRequiredEvent(string? TurnId, Guid RunId);

/// <summary>How long a stage took.</summary>
/// <param name="TurnId">The turn.</param>
/// <param name="Stage">
/// <c>voice.stt_final</c>, <c>run.first_token</c>, <c>voice.tts_first_audio</c> (measured by the server from the end of the utterance),
/// or <c>voice.vad_end</c>, <c>voice.playback_start</c>, <c>voice.barge_in</c> (reported by the client).
/// </param>
/// <param name="Milliseconds">The time.</param>
public sealed record VoiceTimingEvent(string? TurnId, string Stage, double Milliseconds);

/// <summary>Something was refused or failed; the session stays open.</summary>
/// <param name="Code">
/// <c>voice_audio_too_long</c>, <c>voice_chunk_too_large</c>, <c>voice_daily_minutes_exhausted</c>, <c>voice_engine_unavailable</c>,
/// <c>voice_unreadable_audio</c>, <c>voice_run_failed</c> or <c>voice_error</c>.
/// </param>
/// <param name="Message">What to tell the user.</param>
public sealed record VoiceErrorEvent(string Code, string Message)
{
    /// <summary>The turn concerned.</summary>
    public string? TurnId { get; init; }

    /// <summary>The limit that was passed.</summary>
    public long? Limit { get; init; }

    /// <summary>The value that passed it.</summary>
    public long? Actual { get; init; }
}

/// <summary>The server ended the session; a new one is needed to go on.</summary>
/// <param name="Reason"><c>stopped</c>, <c>idle</c> or <c>max_duration</c>.</param>
public sealed record VoiceSessionEndedEvent(string Reason);
