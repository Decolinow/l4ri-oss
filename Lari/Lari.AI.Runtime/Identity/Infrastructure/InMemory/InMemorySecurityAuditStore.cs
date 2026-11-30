using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>A security audit store that keeps entries in memory, for a single process.</summary>
public sealed class InMemorySecurityAuditStore : ISecurityAuditStore
{
    private readonly object _gate = new();
    private readonly List<SecurityAuditEntry> _entries = [];

    /// <inheritdoc />
    public ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _entries.Add(entry);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<SecurityAuditEntry> matches = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(userId)
                        || (entry.UserId?.Equals(userId, StringComparison.Ordinal) ?? false)))
                .OrderByDescending(entry => entry.Timestamp)
                .Take(Math.Max(1, limit))
                .ToArray();
            return ValueTask.FromResult(matches);
        }
    }
}
