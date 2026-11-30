using Lari.AI.Core.Identity.Auditing;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the security audit trail.</summary>
public interface ISecurityAuditStore
{
    /// <summary>Appends an entry.</summary>
    ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists entries of the tenant, optionally only those of <paramref name="userId"/>, up to <paramref name="limit"/> entries.
    /// </summary>
    ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default);
}
