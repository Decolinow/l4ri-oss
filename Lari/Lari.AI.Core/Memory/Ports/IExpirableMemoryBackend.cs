using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Implemented by a memory backend that can list its own memories by creation time, so a retention sweep does not depend on
/// an audit trail that may not outlive a restart.
/// </summary>
public interface IExpirableMemoryBackend
{
    /// <summary>
    /// Lists up to <paramref name="limit"/> memories of <paramref name="tenantId"/> created before
    /// <paramref name="olderThan"/>, oldest first.
    /// </summary>
    Task<IReadOnlyList<ExpiredMemoryRef>> ListExpiredAsync(
        string tenantId,
        DateTimeOffset olderThan,
        int limit,
        CancellationToken cancellationToken = default);
}
