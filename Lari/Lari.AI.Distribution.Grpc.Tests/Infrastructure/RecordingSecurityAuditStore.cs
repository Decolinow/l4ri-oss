using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Distribution.Grpc.Tests.Infrastructure;

internal sealed class RecordingSecurityAuditStore : ISecurityAuditStore
{
    private readonly List<SecurityAuditEntry> _entries = [];

    public IReadOnlyList<SecurityAuditEntry> Entries => _entries;

    public ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
    {
        _entries.Add(entry);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<SecurityAuditEntry>>(_entries);
}
