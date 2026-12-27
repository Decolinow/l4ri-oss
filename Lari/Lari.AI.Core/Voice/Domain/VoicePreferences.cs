using System.Globalization;

namespace Lari.AI.Core.Voice.Domain;

/// <summary>What one user chose about voice. The same choices apply on every channel.</summary>
public sealed record VoicePreferences
{
    /// <summary>The default language.</summary>
    public const string DefaultLanguage = "pt-BR";

    /// <summary>The default voice, a Brazilian Portuguese voice of the local engine.</summary>
    public const string DefaultVoiceId = "pf_dora";

    /// <summary>The slowest speaking rate.</summary>
    public const double MinSpeed = 0.8;

    /// <summary>The fastest speaking rate.</summary>
    public const double MaxSpeed = 1.5;

    /// <summary>
    /// The language the user speaks and hears, as a BCP 47 tag; <c>null</c> lets the transcription engine detect it. Ports that
    /// take an ISO 639-1 code get <see cref="LanguageCode"/>.
    /// </summary>
    public string? Language { get; init; } = DefaultLanguage;

    /// <summary>The voice that reads replies; an identifier of the tenant's speech module.</summary>
    public string VoiceId { get; init; } = DefaultVoiceId;

    /// <summary>Speaking rate, from <see cref="MinSpeed"/> to <see cref="MaxSpeed"/>.</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>Replies play by themselves when they arrive.</summary>
    public bool ReadRepliesAloud { get; init; }

    /// <summary>A recorded message is sent without showing its transcript for review first.</summary>
    public bool SendWithoutReview { get; init; }

    /// <summary>Messaging channels also get the reply as audio; the text is always sent.</summary>
    public bool ReplyWithAudioOnChannels { get; init; }

    /// <summary>The ISO 639-1 code of <see cref="Language"/> (<c>pt</c> for <c>pt-BR</c>); <c>null</c> when it is detected.</summary>
    public string? LanguageCode
        => string.IsNullOrWhiteSpace(Language) ? null : Language.Trim().Split('-', '_')[0].ToLowerInvariant();

    /// <summary>One message per value that is out of range; empty when the preferences are valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!(Speed >= MinSpeed && Speed <= MaxSpeed))
            errors.Add(string.Create(CultureInfo.InvariantCulture, $"{nameof(Speed)} must be between {MinSpeed} and {MaxSpeed}."));
        if (string.IsNullOrWhiteSpace(VoiceId))
            errors.Add($"{nameof(VoiceId)} is required.");
        return errors;
    }
}
