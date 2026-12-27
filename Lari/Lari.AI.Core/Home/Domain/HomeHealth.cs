namespace Lari.AI.Core.Home.Domain;

/// <summary>Whether the home can be reached.</summary>
public enum HomeConnectionStatus
{
    /// <summary>The tenant has not connected a home.</summary>
    NotConfigured,
    /// <summary>The home answers.</summary>
    Connected,
    /// <summary>The home does not answer.</summary>
    Unreachable,
    /// <summary>The home refused the token; a new one is needed.</summary>
    TokenRejected
}

/// <summary>The health of the connection with the home.</summary>
/// <param name="Status">The status now.</param>
/// <param name="LastSeenAt">When the home last answered.</param>
public sealed record HomeHealth(HomeConnectionStatus Status, DateTimeOffset? LastSeenAt = null);

/// <summary>What a connection test found.</summary>
/// <param name="Status">Whether the home answered and accepted the token.</param>
public sealed record HomeConnectionProbe(HomeConnectionStatus Status)
{
    /// <summary>The version of the home software.</summary>
    public string? Version { get; init; }

    /// <summary>The time zone of the home.</summary>
    public string? TimeZone { get; init; }

    /// <summary>How long the home took to answer.</summary>
    public TimeSpan? ResponseTime { get; init; }

    /// <summary>How many entities the home has.</summary>
    public int? EntityCount { get; init; }

    /// <summary>A short explanation of a failure, without the token.</summary>
    public string? Detail { get; init; }
}
