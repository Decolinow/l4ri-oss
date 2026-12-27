namespace Lari.AI.Core.Integrations.OAuth;

/// <summary>
/// A pending authorization: created when an administrator confirms the review step, consumed once by the callback. It holds the
/// SHA-256 of <c>state</c> (never the state), the PKCE verifier sealed with the secret encryption service, and the discovery
/// snapshot the exchange needs, so the replica that receives the callback need not be the one that started the flow.
/// </summary>
public sealed record McpOAuthAttempt(
    string StateHash,
    string TenantId,
    Guid ServerId,
    string UserId,
    string EncryptedVerifier,
    string VerifierIv,
    string RedirectUri,
    string Issuer,
    string TokenEndpoint,
    string ResourceUri,
    string ClientId,
    McpOAuthClientRegistration Registration,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// The subject of the connection the attempt is for when each user has their own; <c>null</c> for the tenant's connection.
    /// </summary>
    public string? Subject { get; init; }

    /// <summary>Identifier of the attempt.</summary>
    public Guid AttemptId { get; init; }

    /// <summary>Revocation endpoint of the authorization server; <c>null</c> when it has none.</summary>
    public string? RevocationEndpoint { get; init; }

    /// <summary>
    /// Key of the tenant secret holding the client secret of a confidential client; <c>null</c> for a public client.
    /// </summary>
    public string? ClientSecretKey { get; init; }

    /// <summary>
    /// How the client authenticates at the token endpoint: <c>none</c>, <c>client_secret_post</c> or <c>client_secret_basic</c>. Default <c>none</c>.
    /// </summary>
    public string TokenAuthMethod { get; init; } = "none";

    /// <summary>Scopes requested. Empty by default.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = [];

    /// <summary>True when the authorization server advertised <c>authorization_response_iss_parameter_supported</c> (RFC 9207).</summary>
    public bool IssuerParameterRequired { get; init; }

    /// <summary>Whether the token response is expected to carry a refresh token.</summary>
    public bool RefreshExpected { get; init; }
}
