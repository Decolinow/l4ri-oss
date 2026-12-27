namespace Lari.AI.Core.Identity.OAuthServer;

/// <summary>
/// The one account-linking client of a tenant: the credentials an external voice service presents, and the only redirect URIs it may be
/// sent back to (compared character by character). Only the hash of the secret is kept.
/// </summary>
public sealed record OAuthLinkClient(
    string TenantId,
    string ClientId,
    string SecretHash,
    IReadOnlyList<string> RedirectUris,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

/// <summary>
/// One linked device: what a user authorized a client to do, and the hashes of the tokens that stand for it. No token value is stored.
/// <see cref="Version"/> makes every change conditional, so concurrent writers cannot overwrite a rotation or a revocation.
/// </summary>
public sealed record OAuthLinkGrant(
    Guid Id,
    string TenantId,
    string UserId,
    string ClientId,
    string Scope,
    string CodeHash,
    string AccessTokenHash,
    DateTimeOffset AccessExpiresAt,
    string RefreshTokenHash,
    string? PreviousRefreshTokenHash,
    DateTimeOffset? RotatedAt,
    DateTimeOffset RefreshExpiresAt,
    string CredentialStamp,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    long Version);

/// <summary>Storage of the account-linking clients and linked devices. Implementations are shared by replicas.</summary>
public interface IOAuthServerStore
{
    /// <summary>The client with this id, or null.</summary>
    ValueTask<OAuthLinkClient?> GetClientAsync(string clientId, CancellationToken cancellationToken = default);

    /// <summary>The client of the tenant, or null.</summary>
    ValueTask<OAuthLinkClient?> GetClientByTenantAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the client of <see cref="OAuthLinkClient.TenantId"/>.</summary>
    ValueTask SaveClientAsync(OAuthLinkClient client, CancellationToken cancellationToken = default);

    /// <summary>Stores a new grant.</summary>
    ValueTask AddGrantAsync(OAuthLinkGrant grant, CancellationToken cancellationToken = default);

    /// <summary>The grant of the tenant with this id, or null.</summary>
    ValueTask<OAuthLinkGrant?> GetGrantAsync(string tenantId, Guid id, CancellationToken cancellationToken = default);

    /// <summary>The grant whose current access token has this hash, or null.</summary>
    ValueTask<OAuthLinkGrant?> FindByAccessTokenAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>The grant whose current or previous refresh token has this hash, or null.</summary>
    ValueTask<OAuthLinkGrant?> FindByRefreshTokenAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>The grant issued for the authorization code with this hash, or null.</summary>
    ValueTask<OAuthLinkGrant?> FindByCodeAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>The grants of the tenant, revoked ones included, newest first; <paramref name="userId"/> null lists every user's.</summary>
    ValueTask<IReadOnlyList<OAuthLinkGrant>> ListGrantsAsync(string tenantId, string? userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="grant"/> over the stored one only when the stored version is <paramref name="expectedVersion"/>, in one
    /// atomic step. Returns false when nothing was written.
    /// </summary>
    ValueTask<bool> TryReplaceGrantAsync(OAuthLinkGrant grant, long expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the user's link marker. Codes and grants made under another marker stop working.
    /// </summary>
    ValueTask SetUserMarkerAsync(string tenantId, string userId, string marker, CancellationToken cancellationToken = default);

    /// <summary>The user's link marker, or null when it was never set.</summary>
    ValueTask<string?> GetUserMarkerAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

/// <summary>That a device was linked to an account.</summary>
public sealed record OAuthLinkNotification(string TenantId, string UserId, string Email, string DisplayName, DateTimeOffset LinkedAt);

/// <summary>Tells a person that a device was linked to their account, for example by email. A host registers one; without it nothing is sent.</summary>
public interface IOAuthLinkNotifier
{
    /// <summary>Sends the notice.</summary>
    Task SendAsync(OAuthLinkNotification notification, CancellationToken cancellationToken = default);
}

/// <summary>Who a valid account-linking access token acts for.</summary>
public sealed record OAuthLinkPrincipal(string TenantId, string UserId, Guid GrantId, string ClientId, string Scope);

/// <summary>Checks access tokens issued by account linking. These tokens are never sessions of the console or the API.</summary>
public interface IOAuthAccessTokenValidator
{
    /// <summary>The principal of an unexpired, unrevoked token that carries <paramref name="requiredScope"/> and whose user is still valid, or null.</summary>
    ValueTask<OAuthLinkPrincipal?> ValidateAsync(string accessToken, string requiredScope, CancellationToken cancellationToken = default);
}
