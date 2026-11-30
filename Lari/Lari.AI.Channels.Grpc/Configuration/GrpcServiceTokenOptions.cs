namespace Lari.AI.Channels.Grpc.Configuration;

/// <summary>
/// A service token bound to one tenant. Configure either
/// <see cref="TokenHash"/> (hex-encoded SHA-256 of the token, preferred so raw
/// tokens do not appear in configuration) or <see cref="Token"/> (raw token,
/// hashed in memory at startup). Exactly one of the two must be set.
/// </summary>
public sealed class GrpcServiceTokenOptions
{
    /// <summary>Tenant bound to the token (required, trimmed, non-empty).</summary>
    public string TenantId { get; set; } = string.Empty;
    /// <summary>Hex-encoded SHA-256 (64 characters) of the token; set this or <see cref="Token"/>, not both.</summary>
    public string? TokenHash { get; set; }
    /// <summary>Raw token, hashed in memory at start-up (trimmed); set this or <see cref="TokenHash"/>, not both.</summary>
    public string? Token { get; set; }
}
