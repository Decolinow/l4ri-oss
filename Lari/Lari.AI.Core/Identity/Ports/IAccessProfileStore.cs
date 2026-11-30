using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// Persists the custom access profiles of a tenant. Built-in profiles are code and never pass through the store. Every method takes the
/// tenant first and never returns or changes another tenant's profile. The stores' unique indexes are the arbiter of names and ids; no
/// caller reads before it writes to decide uniqueness.
/// </summary>
public interface IAccessProfileStore
{
    /// <summary>The tenant's custom profiles ordered by name key (then id).</summary>
    ValueTask<IReadOnlyList<AccessProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Returns the profile with the given id, or <c>null</c> when the tenant has none.</summary>
    ValueTask<AccessProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts the profile with version 1. The store recomputes <see cref="AccessProfile.NameKey"/> from the name.
    /// Returns <see cref="AccessProfileWriteStatus.NameTaken"/> or <see cref="AccessProfileWriteStatus.IdTaken"/> on a duplicate.
    /// </summary>
    ValueTask<AccessProfileWriteResult> CreateAsync(AccessProfile profile, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare and swap on the version: replaces the stored definition only when its version is <paramref name="expectedVersion"/>, and
    /// stores it with version <c>expectedVersion + 1</c>. The id, tenant, creation time and creator of the stored profile are kept.
    /// </summary>
    ValueTask<AccessProfileWriteResult> ReplaceAsync(
        AccessProfile profile,
        long expectedVersion,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the profile; false when there was none.</summary>
    ValueTask<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default);

    /// <summary>Number of custom profiles of the tenant (the 100-profile limit).</summary>
    ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken = default);
}
