namespace Lari.AI.Core.Identity.Authentication;

/// <summary>
/// A server-side authentication session. Only a hash of the token is kept.
/// </summary>
/// <param name="TokenHash">Hash of the bearer token; the token itself is never stored.</param>
/// <param name="UserId">The signed-in user.</param>
/// <param name="TenantId">The tenant the session belongs to.</param>
/// <param name="CreatedAt">When the session was created.</param>
/// <param name="ExpiresAt">When the session stops being valid.</param>
public sealed record AuthenticationSession(
    string TokenHash,
    string UserId,
    string TenantId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);
