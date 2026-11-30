using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// In-memory <see cref="IStoragePreferenceStore"/> for tests and single-node
/// hosts. Not durable across restarts — a persistence-backed
/// implementation is a future follow-up, same status as the other
/// process-local stores in this codebase.
/// </summary>
public sealed class InMemoryStoragePreferenceStore : IStoragePreferenceStore
{
    private readonly ConcurrentDictionary<(string TenantId, string Usage), StoragePreferenceRecord> _records = new();

    /// <inheritdoc />
    public ValueTask<StoragePreferenceRecord?> GetAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _records.TryGetValue(Key(tenantId, usage), out var record);
        return ValueTask.FromResult(record);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<StoragePreferenceRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = Normalize(tenantId);
        IReadOnlyList<StoragePreferenceRecord> records = _records
            .Where(pair => pair.Key.TenantId == normalizedTenant)
            .Select(pair => pair.Value)
            .OrderBy(record => record.Usage, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ValueTask.FromResult(records);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(StoragePreferenceRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(record);
        _records[Key(record.TenantId, record.Usage)] = record;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_records.TryRemove(Key(tenantId, usage), out _));
    }

    private static (string, string) Key(string tenantId, string usage)
        => (Normalize(tenantId), Normalize(usage));

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
