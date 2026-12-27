using System.Globalization;

namespace Lari.AI.Core.Voice.Domain;

/// <summary>The accepted values of one voice limit, so a screen can show them next to the current value.</summary>
/// <param name="Min">The smallest accepted value.</param>
/// <param name="Max">The largest accepted value.</param>
/// <param name="Default">The value of a tenant that saved none.</param>
public sealed record VoiceLimitRange(long Min, long Max, long Default)
{
    /// <summary>Whether <paramref name="value"/> is accepted.</summary>
    public bool Contains(long value) => value >= Min && value <= Max;
}

/// <summary>
/// The voice limits of a tenant. Nothing over a limit is cut without saying so: audio over a limit is refused with the number,
/// and reply text over <see cref="MaxSpokenCharacters"/> is left as text and marked as not read.
/// </summary>
public sealed record VoiceLimitsOptions
{
    private const long Megabyte = 1024 * 1024;

    /// <summary>Range of <see cref="MaxMessageSeconds"/>.</summary>
    public static readonly VoiceLimitRange MessageSecondsRange = new(10, 600, 120);

    /// <summary>Range of <see cref="MaxMessageBytes"/>.</summary>
    public static readonly VoiceLimitRange MessageBytesRange = new(Megabyte, 25 * Megabyte, 10 * Megabyte);

    /// <summary>Range of <see cref="MaxUtteranceSeconds"/>.</summary>
    public static readonly VoiceLimitRange UtteranceSecondsRange = new(10, 180, 60);

    /// <summary>Range of <see cref="EndOfSpeechSilenceMilliseconds"/>.</summary>
    public static readonly VoiceLimitRange EndOfSpeechSilenceRange = new(300, 2000, 600);

    /// <summary>Range of <see cref="DailyMinutesPerUser"/>.</summary>
    public static readonly VoiceLimitRange DailyMinutesRange = new(0, 600, 60);

    /// <summary>Range of <see cref="MaxSpokenCharacters"/>.</summary>
    public static readonly VoiceLimitRange SpokenCharactersRange = new(200, 20_000, 3000);

    /// <summary>Range of <see cref="AudioRetentionDays"/>.</summary>
    public static readonly VoiceLimitRange AudioRetentionDaysRange = new(0, 30, 7);

    /// <summary>Range of <see cref="ConversationSessionMinutes"/>.</summary>
    public static readonly VoiceLimitRange ConversationSessionMinutesRange = new(5, 120, 30);

    /// <summary>Range of <see cref="ConversationIdleSeconds"/>.</summary>
    public static readonly VoiceLimitRange ConversationIdleSecondsRange = new(30, 600, 120);

    /// <summary>Range of <see cref="MaxChannelNoteSeconds"/>.</summary>
    public static readonly VoiceLimitRange ChannelNoteSecondsRange = new(10, 900, 300);

    /// <summary>The longest voice message recorded in the application.</summary>
    public int MaxMessageSeconds { get; init; } = (int)MessageSecondsRange.Default;

    /// <summary>The largest audio accepted, from the application or a channel.</summary>
    public long MaxMessageBytes { get; init; } = MessageBytesRange.Default;

    /// <summary>The longest single utterance in conversation mode.</summary>
    public int MaxUtteranceSeconds { get; init; } = (int)UtteranceSecondsRange.Default;

    /// <summary>The silence that ends an utterance in conversation mode.</summary>
    public int EndOfSpeechSilenceMilliseconds { get; init; } = (int)EndOfSpeechSilenceRange.Default;

    /// <summary>Minutes of voice, heard plus spoken, one user may use per day; 0 allows none.</summary>
    public int DailyMinutesPerUser { get; init; } = (int)DailyMinutesRange.Default;

    /// <summary>The most characters of one reply that are spoken.</summary>
    public int MaxSpokenCharacters { get; init; } = (int)SpokenCharactersRange.Default;

    /// <summary>Days a recorded audio is kept; 0 deletes it as soon as it is transcribed.</summary>
    public int AudioRetentionDays { get; init; } = (int)AudioRetentionDaysRange.Default;

    /// <summary>The longest conversation mode session.</summary>
    public int ConversationSessionMinutes { get; init; } = (int)ConversationSessionMinutesRange.Default;

    /// <summary>Seconds without speech after which conversation mode ends.</summary>
    public int ConversationIdleSeconds { get; init; } = (int)ConversationIdleSecondsRange.Default;

    /// <summary>The longest voice note or audio accepted from a messaging channel.</summary>
    public int MaxChannelNoteSeconds { get; init; } = (int)ChannelNoteSecondsRange.Default;

    /// <summary>Keeps the audio of conversation mode. Off by default: only the transcripts are kept.</summary>
    public bool StoreConversationAudio { get; init; }

    /// <summary>One message per value that is out of range; empty when the limits are valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        Check(nameof(MaxMessageSeconds), MaxMessageSeconds, MessageSecondsRange);
        Check(nameof(MaxMessageBytes), MaxMessageBytes, MessageBytesRange);
        Check(nameof(MaxUtteranceSeconds), MaxUtteranceSeconds, UtteranceSecondsRange);
        Check(nameof(EndOfSpeechSilenceMilliseconds), EndOfSpeechSilenceMilliseconds, EndOfSpeechSilenceRange);
        Check(nameof(DailyMinutesPerUser), DailyMinutesPerUser, DailyMinutesRange);
        Check(nameof(MaxSpokenCharacters), MaxSpokenCharacters, SpokenCharactersRange);
        Check(nameof(AudioRetentionDays), AudioRetentionDays, AudioRetentionDaysRange);
        Check(nameof(ConversationSessionMinutes), ConversationSessionMinutes, ConversationSessionMinutesRange);
        Check(nameof(ConversationIdleSeconds), ConversationIdleSeconds, ConversationIdleSecondsRange);
        Check(nameof(MaxChannelNoteSeconds), MaxChannelNoteSeconds, ChannelNoteSecondsRange);
        return errors;

        void Check(string name, long value, VoiceLimitRange range)
        {
            if (!range.Contains(value))
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"{name} must be between {range.Min} and {range.Max}."));
        }
    }
}
