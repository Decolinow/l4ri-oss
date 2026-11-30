using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Durable work queue for RAG collection cleanup. It is separate from <see cref="IRagCatalogStore"/> so existing
/// catalog implementers keep compiling. Every operation is tenant-scoped: a task of one tenant is invisible to
/// another tenant and cannot be completed or changed by it.
/// </summary>
public interface IRagCleanupStore
{
    /// <summary>Stores the task, replacing a task with the same <see cref="RagCleanupTask.Id"/> (idempotent).</summary>
    ValueTask EnqueueAsync(
        RagCleanupTask task,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the tenant's tasks, oldest first, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<RagCleanupTask>> ListAsync(
        string tenantId,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the task. Returns false when it does not exist for the tenant.</summary>
    ValueTask<bool> CompleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Increments <see cref="RagCleanupTask.Attempts"/>, stores the error text and updates <see cref="RagCleanupTask.UpdatedAt"/>.</summary>
    ValueTask RecordFailureAsync(
        Guid id,
        string tenantId,
        string error,
        CancellationToken cancellationToken = default);
}
