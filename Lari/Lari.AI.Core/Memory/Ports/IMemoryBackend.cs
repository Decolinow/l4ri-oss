using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// One storage tier of the memory service (full text, vector). The service writes to every active backend and merges their search
/// results, so a backend only has to store and find; ranking, governance, audit and idempotency belong to the service.
/// </summary>
public interface IMemoryBackend
{
    /// <summary>Stable name of the backend; it keys the per-tier results handed to the rankers.</summary>
    string BackendName { get; }

    /// <summary>The module category that must be enabled for the tenant before the backend is used, or <see langword="null"/> when it is always active (the full-text tier).</summary>
    ModuleCategory? RequiredCategory { get; }

    /// <summary>Stores the memory. Writing an id the backend already holds replaces it.</summary>
    Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default);

    /// <summary>Returns up to <paramref name="limit"/> memories of the user, best first, with scores from 0 to 1 on the backend own scale.</summary>
    Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the memory of the owner; <see langword="false"/> when the backend did not hold it.</summary>
    Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one memory by id for its owner, or <see langword="null"/> when the backend does not hold it or cannot read by id (the
    /// default: the vector and graph tiers keep it). The full-text tiers implement it.
    /// </summary>
    Task<UserMemory?> GetAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<UserMemory?>(null);

    /// <summary>
    /// Whether the backend already holds <paramref name="memoryId"/> for this owner, or <see langword="null"/> when it
    /// cannot tell. A retried idempotent save uses it to know which writes of the attempt created a memory, so a failed
    /// retry never deletes what an earlier successful attempt stored. The default answers "cannot tell", which makes the
    /// service leave a keyed memory in that backend instead of deleting it.
    /// </summary>
    Task<bool?> ExistsAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(null);
}
