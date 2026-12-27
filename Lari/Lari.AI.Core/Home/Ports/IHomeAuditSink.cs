using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>Records what happens in the home.</summary>
public interface IHomeAuditSink
{
    /// <summary>Adds a record to the audit of the tenant of its actor.</summary>
    ValueTask WriteAsync(HomeAuditEntry entry, CancellationToken cancellationToken = default);
}
