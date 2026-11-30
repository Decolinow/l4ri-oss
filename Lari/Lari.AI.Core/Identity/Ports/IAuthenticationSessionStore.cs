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
