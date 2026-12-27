using System.Collections.Concurrent;
using Lari.AI.Core.Scheduling.Ports;

namespace Lari.AI.Runtime.Scheduling.Infrastructure;

/// <summary>A run store that keeps the records in memory, for a single process.</summary>
public sealed class InMemoryScheduledTriggerRunStore : IScheduledTriggerRunStore
{
    private readonly ConcurrentDictionary<string, ScheduledTriggerRunRecord> _records =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool IsDurable => false;

    /// <inheritdoc />
    public Task<ScheduledTriggerRunRecord?> GetAsync(
        string triggerName,
        string tenantId,
        CancellationToken cancellationToken)
        => Task.FromResult(_records.GetValueOrDefault(Key(triggerName, tenantId)));

    /// <inheritdoc />
    public Task SaveAsync(ScheduledTriggerRunRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        _records[Key(record.TriggerName, record.TenantId)] = record;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ScheduledTriggerRunRecord>> ListAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ScheduledTriggerRunRecord>>(
            _records.Values
                .OrderBy(record => record.TriggerName, StringComparer.Ordinal)
                .ThenBy(record => record.TenantId, StringComparer.Ordinal)
                .ToArray());

    private static string Key(string triggerName, string tenantId) => triggerName + "\n" + tenantId;
}
