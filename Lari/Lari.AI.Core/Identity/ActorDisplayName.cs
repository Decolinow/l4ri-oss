using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Core.Identity;

/// <summary>The name of an acting user, copied into a record so it still says who acted after the account is gone.</summary>
public static class ActorDisplayName
{
    /// <summary>
    /// The display name (else the user name) of the account, the same value the security audit keeps; null when there is no user
    /// store, no account or the store cannot answer: naming never stops a record.
    /// </summary>
    public static async ValueTask<string?> ResolveAsync(
        IUserAccessStore? users, string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        if (users is null || string.IsNullOrWhiteSpace(userId)) return null;
        try
        {
            var profile = (await users.GetByIdAsync(tenantId, userId, cancellationToken).ConfigureAwait(false))?.Profile;
            var name = string.IsNullOrWhiteSpace(profile?.DisplayName) ? profile?.UserName : profile.DisplayName;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }
}
