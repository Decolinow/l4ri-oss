namespace Lari.AI.Core.Home.Domain;

/// <summary>Where a request about the home came from.</summary>
public enum HomeChannel
{
    /// <summary>The web console.</summary>
    Console,
    /// <summary>WhatsApp.</summary>
    WhatsApp,
    /// <summary>Telegram.</summary>
    Telegram,
    /// <summary>The Alexa skill.</summary>
    Alexa,
    /// <summary>Any other way, such as an API client.</summary>
    Other
}

/// <summary>What kind of person is asking.</summary>
public enum HomeProfile
{
    /// <summary>A voice or person that was not recognised: only what guests were granted.</summary>
    Guest = 0,
    /// <summary>A child: own grants, low risk only.</summary>
    Child = 1,
    /// <summary>An adult.</summary>
    Adult = 2
}

/// <summary>Who is asking for something in the home, and how.</summary>
public sealed record HomeActor
{
    private HomeActor(string tenantId, string? userId, HomeProfile profile, HomeChannel channel, bool isVoice, bool voiceRecognized)
    {
        TenantId = tenantId;
        UserId = userId;
        Profile = profile;
        Channel = channel;
        IsVoice = isVoice;
        VoiceRecognized = voiceRecognized;
    }

    /// <summary>A known user. A voice input counts as recognised only when <paramref name="voiceRecognized"/> says so.</summary>
    public static HomeActor ForUser(string tenantId, string userId, HomeProfile profile, HomeChannel channel, bool isVoice = false, bool voiceRecognized = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return new HomeActor(tenantId, userId, profile, channel, isVoice, isVoice && voiceRecognized);
    }

    /// <summary>A voice that was not recognised: a guest, with no user.</summary>
    public static HomeActor ForUnrecognizedVoice(string tenantId, HomeChannel channel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new HomeActor(tenantId, null, HomeProfile.Guest, channel, true, false);
    }

    /// <summary>The tenant that owns the home.</summary>
    public string TenantId { get; }

    /// <summary>The user; <c>null</c> for an unrecognised voice.</summary>
    public string? UserId { get; }

    /// <summary>The profile that limits what is allowed.</summary>
    public HomeProfile Profile { get; }

    /// <summary>The channel of the request.</summary>
    public HomeChannel Channel { get; }

    /// <summary>Whether the request was spoken.</summary>
    public bool IsVoice { get; }

    /// <summary>Whether the voice was linked to the user. A recognised voice is not a password.</summary>
    public bool VoiceRecognized { get; }

    /// <summary>The most dangerous class this actor may ask for: <see cref="HomeRiskClass.High"/> for adults (still needs a console approval), <see cref="HomeRiskClass.Low"/> otherwise.</summary>
    public HomeRiskClass MaxRisk => Profile == HomeProfile.Adult ? HomeRiskClass.High : HomeRiskClass.Low;
}
