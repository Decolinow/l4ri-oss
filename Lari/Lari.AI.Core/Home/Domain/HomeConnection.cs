using Lari.AI.Core.Secrets.Domain;

namespace Lari.AI.Core.Home.Domain;

/// <summary>The home a tenant connected. The token is stored encrypted and is never returned to a client.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="BaseUrl">The address of the home.</param>
/// <param name="Token">The access token, encrypted.</param>
/// <param name="TokenHint">The last characters of the token, to tell tokens apart.</param>
/// <param name="TokenSavedAt">When the token was saved.</param>
public sealed record HomeConnection(string TenantId, Uri BaseUrl, EncryptedValue Token, string TokenHint, DateTimeOffset TokenSavedAt)
{
    /// <summary>The status at the last check.</summary>
    public HomeConnectionStatus Status { get; init; } = HomeConnectionStatus.Unreachable;

    /// <summary>When the home last answered.</summary>
    public DateTimeOffset? LastSeenAt { get; init; }
}
