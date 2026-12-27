namespace Lari.AI.Core.Integrations.OAuth;

/// <summary>The state of the authorization an MCP server was granted.</summary>
public enum McpOAuthConnectionStatus
{
    /// <summary>No authorization has been granted.</summary>
    NotConnected,
    /// <summary>An authorization is granted and usable.</summary>
    Connected,
    /// <summary>The server has to be authorized again by an administrator.</summary>
    NeedsAuthorization,
    /// <summary>The last authorization or refresh failed; see <c>LastError</c>.</summary>
    Failed
}

/// <summary>How the client id of a connection was obtained.</summary>
public enum McpOAuthClientRegistration
{
    /// <summary>The client id was configured by the administrator.</summary>
    PreRegistered,
    /// <summary>The client registered itself at the authorization server.</summary>
    Dynamic,
    /// <summary>The client id is the address of the metadata document the host serves.</summary>
    MetadataDocument
}

/// <summary>
/// Everything that belongs to one granted authorization of an MCP server. It holds <b>no token</b>: the access and refresh
/// tokens are one tenant secret (<see cref="TokenSecretKey"/>, under the reserved prefix of <see cref="McpOAuthSecretKeys"/>).
/// <see cref="ConnectionId"/> changes on every authorization, so a pooled session of an earlier grant is never reused.
/// </summary>
public sealed record McpOAuthConnection(
    string TenantId,
    Guid ServerId,
    string Subject,
    Guid ConnectionId,
    McpOAuthConnectionStatus Status,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The authorization server that issued the grant.</summary>
    public string? Issuer { get; init; }

    /// <summary>The canonical URI of the MCP server the token was issued for (RFC 8707); the token is sent only there.</summary>
    public string? ResourceUri { get; init; }

    /// <summary>Token endpoint of the authorization server.</summary>
    public string? TokenEndpoint { get; init; }

    /// <summary>Revocation endpoint of the authorization server; <c>null</c> when it has none.</summary>
    public string? RevocationEndpoint { get; init; }

    /// <summary>The OAuth client id.</summary>
    public string? ClientId { get; init; }

    /// <summary>How the client id was obtained.</summary>
    public McpOAuthClientRegistration? Registration { get; init; }

    /// <summary>The key of the client secret (a tenant secret) of a confidential client; <c>null</c> for a public client.</summary>
    public string? ClientSecretKey { get; init; }

    /// <summary>How the client authenticates at the token endpoint: <c>none</c>, <c>client_secret_post</c> or <c>client_secret_basic</c>.</summary>
    public string TokenAuthMethod { get; init; } = "none";

    /// <summary>The redirect URI a dynamically registered client was registered with; a changed callback address needs a new registration.</summary>
    public string? RegisteredRedirectUri { get; init; }

    /// <summary>
    /// The <c>registration_client_uri</c> (RFC 7592) of a dynamically registered client whose authorization server lets it be
    /// deleted; <c>null</c> otherwise. Its access token is the secret <see cref="McpOAuthSecretKeys.Registration"/>.
    /// </summary>
    public string? RegistrationClientUri { get; init; }

    /// <summary>Scopes the authorization server granted. Empty by default.</summary>
    public IReadOnlyList<string> GrantedScopes { get; init; } = [];

    /// <summary>The scopes a server asked for with <c>insufficient_scope</c> and that the administrator must authorize again.</summary>
    public IReadOnlyList<string> RequiredScopes { get; init; } = [];

    /// <summary>Whether a refresh token is held (in the token secret).</summary>
    public bool HasRefreshToken { get; init; }

    /// <summary>When the access token expires; <c>null</c> when unknown.</summary>
    public DateTimeOffset? AccessTokenExpiresAt { get; init; }

    /// <summary>When the authorization was granted.</summary>
    public DateTimeOffset? ConnectedAt { get; init; }

    /// <summary>Who granted the authorization.</summary>
    public string? ConnectedBy { get; init; }

    /// <summary>When the access token was last refreshed.</summary>
    public DateTimeOffset? LastRefreshAt { get; init; }

    /// <summary>A sanitised reason (never a token, a code or a URL query).</summary>
    public string? LastError { get; init; }

    /// <summary>Key of the tenant secret that holds the access and refresh tokens.</summary>
    public string? TokenSecretKey { get; init; }
}
