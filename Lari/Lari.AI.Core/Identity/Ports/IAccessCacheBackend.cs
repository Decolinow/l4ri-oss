namespace Lari.AI.Core.Identity.Ports;

/// <summary>What the shared layer answered for one user: the tenant's current epoch and the stored value, when there is one.</summary>
public readonly record struct AccessCacheRead(long Epoch, string? Value);

/// <summary>How a write of the shared layer ended.</summary>
public enum AccessCacheWriteOutcome
{
    /// <summary>The value is stored.</summary>
    Stored,

    /// <summary>The tenant's epoch moved after the caller read it, so the value (computed from older data) was refused.</summary>
    EpochChanged,

    /// <summary>The layer chose not to store (memory pressure); nothing is wrong, the next request asks the stores again.</summary>
    Skipped
}

/// <summary>
/// An invalidation another process (or this one) announced. <see cref="TenantId"/> is null when the feed could not guarantee delivery
/// (it reconnected): every tenant must be treated as invalidated.
/// </summary>
public sealed record AccessInvalidationNotice(string? TenantId, long Epoch);

/// <summary>
/// The shared (L2) layer of the access cache, opaque on purpose: it stores strings and a per-tenant epoch and knows nothing about
/// permissions. Serialisation and the integrity protection of the values live above it (so a fake backend exercises the same tamper
/// checks as Redis). Implementations throw on any failure (a timeout is a failure); the caching resolver counts it, opens its circuit and
/// answers from the stores, so a backend never has to decide what is safe.
/// </summary>
public interface IAccessCacheBackend
{
    /// <summary>The tenant's epoch and the user's stored value (null when none or expired). One round trip.</summary>
    ValueTask<AccessCacheRead> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="value"/> only while the tenant's epoch still equals <paramref name="expectedEpoch"/> (an atomic compare and set).</summary>
    ValueTask<AccessCacheWriteOutcome> WriteAsync(
        string tenantId,
        string userId,
        long expectedEpoch,
        string value,
        CancellationToken cancellationToken = default);

    /// <summary>Raises the tenant's epoch (it never goes down, also after a restart or a flush of the server), announces it to every process, returns the new epoch.</summary>
    ValueTask<long> BumpAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True while an announcement of another process would reach this one. While false the process cache (L1) is bypassed, because a
    /// revocation could be missed.
    /// </summary>
    bool IsInvalidationFeedHealthy { get; }

    /// <summary>Raised when an invalidation is announced (by any process, this one included) and when the feed reconnects (tenant null).</summary>
    event Action<AccessInvalidationNotice>? Invalidated;
}

/// <summary>
/// Raised by the access cache when the access of any user of a tenant may have changed, in this process or in another. A hub uses it to
/// re-check its open connections. Not raised when no cache is configured.
/// </summary>
public interface IAccessChangeNotifier
{
    /// <summary>The tenant id; null means "every tenant" (the feed reconnected and may have missed messages).</summary>
    event Action<string?>? TenantAccessChanged;
}

/// <summary>The access cache could not take an invalidation and the host runs in strict mode: the change must not be written.</summary>
public sealed class AccessCacheUnavailableException : Exception
{
    /// <summary>Creates the exception with a default message.</summary>
    public AccessCacheUnavailableException()
        : base("The access cache could not take the invalidation (Lari:Access:Cache:Strict is on), so the access change was not written.")
    {
    }

    /// <summary>Creates the exception with the failure of the shared cache as its cause.</summary>
    public AccessCacheUnavailableException(Exception inner)
        : base("The access cache could not take the invalidation (Lari:Access:Cache:Strict is on), so the access change was not written.", inner)
    {
    }
}
