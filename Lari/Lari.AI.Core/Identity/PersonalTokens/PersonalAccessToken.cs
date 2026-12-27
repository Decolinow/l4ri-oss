namespace Lari.AI.Core.Identity.PersonalTokens;

/// <summary>
/// A personal access token: a long-lived bearer credential a user creates for a script or an integration, limited to the permissions
/// it was created with and to the user's own current access. Only the SHA-256 hash of the value is stored; the value is shown once,
/// when the token is created.
/// </summary>
/// <param name="Id">The token id, used to list and revoke it.</param>
/// <param name="TenantId">The tenant of the user, normalized (trimmed, lower case).</param>
/// <param name="UserId">The user the token acts as.</param>
/// <param name="Name">A label the user chose, 1 to 80 characters.</param>
/// <param name="TokenPrefix">The first characters of the value, so the user can recognise the token in a list. Not a secret.</param>
/// <param name="SecretHash">Lower-case hex SHA-256 of the token value.</param>
/// <param name="Permissions">The permissions the token may use, sorted; a subset of what the user held at creation.</param>
/// <param name="CreatedAt">When the token was created.</param>
/// <param name="ExpiresAt">When the token stops working. Every token expires.</param>
/// <param name="LastUsedAt">The last time the token authenticated a request (updated at most once a minute); <c>null</c> when it never did.</param>
/// <param name="RevokedAt">When the token was revoked; <c>null</c> while it is not.</param>
/// <param name="RevokedBy">The user id that revoked it.</param>
public sealed record PersonalAccessToken(
    Guid Id,
    string TenantId,
    string UserId,
    string Name,
    string TokenPrefix,
    string SecretHash,
    IReadOnlyList<string> Permissions,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastUsedAt = null,
    DateTimeOffset? RevokedAt = null,
    string? RevokedBy = null)
{
    /// <summary>True when the token is neither revoked nor expired at <paramref name="now"/>.</summary>
    public bool IsActive(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;
}

/// <summary>The result of creating a token: the stored record and the only copy of the value.</summary>
/// <param name="Token">The stored record (without the value).</param>
/// <param name="Value">The token value to send as <c>Authorization: Bearer</c>. It is never stored and cannot be read again.</param>
public sealed record PersonalAccessTokenCreated(PersonalAccessToken Token, string Value);
