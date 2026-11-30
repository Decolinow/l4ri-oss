using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

/// <summary>A retrieval cleanup store that keeps its entries in memory, for a single process.</summary>
public sealed class InMemoryRagCleanupStore : IRagCleanupStore
{
    private readonly ConcurrentDictionary<Guid, RagCleanupTask> _tasks = [];

    /// <inheritdoc />
    public ValueTask EnqueueAsync(
        RagCleanupTask task,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(task);
        _tasks.AddOrUpdate(
            task.Id,
            task,
            (_, existing) => HasTenant(existing.TenantId, task.TenantId)
                ? task
                : throw new UnauthorizedAccessException("The cleanup task belongs to another tenant and cannot be overwritten."));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagCleanupTask>> ListAsync(
        string tenantId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<RagCleanupTask>>(
            _tasks.Values
                .Where(task => HasTenant(task.TenantId, tenantId))
                .OrderBy(task => task.CreatedAt)
                .ThenBy(task => task.Id)
                .Take(Math.Max(0, limit))
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask<bool> CompleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_tasks.TryGetValue(id, out var task) && HasTenant(task.TenantId, tenantId))
        {
            if (_tasks.TryRemove(new KeyValuePair<Guid, RagCleanupTask>(id, task)))
            {
                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public ValueTask RecordFailureAsync(
        Guid id,
        string tenantId,
        string error,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_tasks.TryGetValue(id, out var task) && HasTenant(task.TenantId, tenantId))
        {
            var updated = task with
            {
                Attempts = task.Attempts + 1,
                LastError = error,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            if (_tasks.TryUpdate(id, updated, task))
            {
                break;
            }
        }

        return ValueTask.CompletedTask;
    }

    private static bool HasTenant(string left, string right)
        => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
