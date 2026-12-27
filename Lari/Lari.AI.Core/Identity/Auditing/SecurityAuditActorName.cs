using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Core.Identity.Auditing;

/// <summary>Copies the display name of the acting user into an audit entry, for an <see cref="ISecurityAuditStore"/> to store.</summary>
public static class SecurityAuditActorName
{
    /// <summary>
    /// The entry with <see cref="SecurityAuditEntry.ActorName"/> set to the display name (else the user name) of its account. An entry
    /// that already has a name, has no account, or whose account cannot be read is returned as it is: naming never stops a record.
    /// </summary>
    public static async ValueTask<SecurityAuditEntry> WithActorNameAsync(
        this SecurityAuditEntry entry, IUserAccessStore? users, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (users is null || entry.ActorName is not null || string.IsNullOrWhiteSpace(entry.UserId)) return entry;
        var name = await ActorDisplayName.ResolveAsync(users, entry.TenantId, entry.UserId, cancellationToken).ConfigureAwait(false);
        return name is null ? entry : entry with { ActorName = name };
    }
}
