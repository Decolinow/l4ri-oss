using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the user accounts of the tenants.</summary>
public interface IUserAccessStore
{
    /// <summary>Whether the tenant has any account.</summary>
    ValueTask<bool> AnyAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Returns the account with the id, or <c>null</c>.</summary>
    ValueTask<UserAccessAccount?> GetByIdAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the account with the email, or <c>null</c>.</summary>
    ValueTask<UserAccessAccount?> GetByEmailAsync(
        string tenantId,
        string email,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the account with the user name, or <c>null</c>.</summary>
    ValueTask<UserAccessAccount?> GetByUserNameAsync(
        string tenantId,
        string userName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the account linked to the identity (<paramref name="provider"/>, <paramref name="subject"/>), or <c>null</c>.
    /// </summary>
    ValueTask<UserAccessAccount?> GetByExternalLoginAsync(
        string tenantId,
        string provider,
        string subject,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the users of the tenant.</summary>
    ValueTask<IReadOnlyList<UserAccessProfile>> ListProfilesAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the account.</summary>
    ValueTask UpsertAsync(
        UserAccessAccount account,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets only the active flag and the update stamp of one account, leaving every other field (password hash, MFA material, external
    /// logins) as it is. An administrative access change uses it so that it cannot overwrite what another request changed concurrently.
    /// Returns false when the account does not exist.
    /// </summary>
    ValueTask<bool> SetActiveAsync(
        string tenantId,
        string userId,
        bool isActive,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the account of one user in one tenant; returns false when it does not exist. A store that does not implement it throws
    /// <see cref="NotSupportedException"/>, and users of that host cannot be deleted.
    /// </summary>
    ValueTask<bool> DeleteAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This user store does not delete accounts.");
}
