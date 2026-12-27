using Lari.AI.Core.Identity.Authentication;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the authentication sessions by token hash.</summary>
public interface IAuthenticationSessionStore
{
    /// <summary>Stores the session, replacing one with the same token hash.</summary>
    ValueTask SetAsync(
        AuthenticationSession session,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the session for the token hash, or <c>null</c> when there is none.</summary>
    ValueTask<AuthenticationSession?> GetAsync(
        string tokenHash,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the end of a session that still exists; a revoked or expired one stays gone. The stores of LARI do this in one
    /// operation. This default reads and then writes, which a revocation in between can undo: a store shared by replicas must
    /// override it.
    /// </summary>
    async ValueTask TouchAsync(
        string tokenHash,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(tokenHash, cancellationToken) is { } session)
        {
            await SetAsync(session with { ExpiresAt = expiresAt }, cancellationToken);
        }
    }

    /// <summary>
    /// The unexpired sessions of the user in the tenant, or <c>null</c> when the store cannot list them (this default).
    /// </summary>
    ValueTask<IReadOnlyList<AuthenticationSession>?> ListForUserTenantAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<AuthenticationSession>?>(null);

    /// <summary>
    /// Records which client is using a session that still exists, and when. This default records nothing.
    /// </summary>
    ValueTask DescribeAsync(
        string tokenHash,
        string? userAgent,
        string? network,
        DateTimeOffset seenAt,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <summary>Removes the session of the token hash.</summary>
    ValueTask RevokeAsync(
        string tokenHash,
        CancellationToken cancellationToken = default);

    /// <summary>Removes every session of the user in the tenant.</summary>
    ValueTask RevokeForUserTenantAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default);
}
