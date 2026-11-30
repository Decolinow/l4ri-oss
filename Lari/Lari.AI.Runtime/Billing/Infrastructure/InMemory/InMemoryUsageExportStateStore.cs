using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IUsageExportStateStore"/> for tests and for hosts that choose to register it. It is not registered by default:
/// an export state that dies with the process would make the export write every day again after each restart, and would let the raw-row
/// retention believe nothing was exported. Durable state lives in MongoDB or PostgreSQL.
/// </summary>
public sealed class InMemoryUsageExportStateStore : IUsageExportStateStore
{
    private readonly ConcurrentDictionary<(string TenantId, DateOnly Day, UsageExportDataset Dataset), UsageExportDayState> _days = new();
    private readonly ConcurrentDictionary<string, UsageExportStatus> _statuses = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageExportDayState>> ListDaysAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<UsageExportDayState> states = _days
            .Where(entry => entry.Key.TenantId == tenantId && entry.Key.Day >= from && entry.Key.Day <= toInclusive)
            .Select(entry => entry.Value)
            .OrderBy(state => state.Day)
            .ThenBy(state => state.Dataset)
            .ToArray();
        return ValueTask.FromResult(states);
    }

    /// <inheritdoc />
    public ValueTask SaveDayAsync(UsageExportDayState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        cancellationToken.ThrowIfCancellationRequested();
        _days[(state.TenantId, state.Day, state.Dataset)] = state;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask InvalidateDaysAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var day in days.Distinct())
        {
            foreach (var dataset in Enum.GetValues<UsageExportDataset>())
            {
                _days.TryRemove((tenantId, day, dataset), out _);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<UsageExportStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _statuses.TryGetValue(tenantId, out var status) ? status : new UsageExportStatus(tenantId, null, null, null, 0, 0));
    }

    /// <inheritdoc />
    public ValueTask SaveStatusAsync(UsageExportStatus status, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        cancellationToken.ThrowIfCancellationRequested();
        _statuses[status.TenantId] = status;
        return ValueTask.CompletedTask;
    }
}
