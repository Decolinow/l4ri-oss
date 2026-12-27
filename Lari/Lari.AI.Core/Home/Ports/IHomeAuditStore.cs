using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>An audit of the home that can also be searched and purged.</summary>
public interface IHomeAuditStore : IHomeAuditSink
{
    /// <summary>A page of the audit of a tenant, newest first.</summary>
    ValueTask<HomeAuditPage> QueryAsync(string tenantId, HomeAuditFilter filter, CancellationToken cancellationToken = default);
    /// <summary>Deletes the records older than <paramref name="before"/> and returns how many were deleted.</summary>
    ValueTask<long> PurgeBeforeAsync(string tenantId, DateTimeOffset before, CancellationToken cancellationToken = default);
}
