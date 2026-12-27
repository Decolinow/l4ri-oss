using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;

namespace Lari.AI.Core.Home.InMemory;

/// <summary><see cref="IHomeAuditStore"/> held in memory. Records leave only through <see cref="PurgeBeforeAsync"/>.</summary>
public sealed class InMemoryHomeAuditStore : IHomeAuditStore
{
    private readonly Lock _gate = new();
    private readonly List<HomeAuditEntry> _entries = [];

    /// <inheritdoc />
    public ValueTask WriteAsync(HomeAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate) _entries.Add(entry);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<HomeAuditPage> QueryAsync(string tenantId, HomeAuditFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var after = HomeAuditCursor.Parse(filter.Cursor);
        var limit = Math.Clamp(filter.Limit, 1, HomeAuditCursor.MaxPageSize);
        List<HomeAuditEntry> matches;
        lock (_gate)
        {
            matches = [.. _entries
                .Where(entry => entry.Actor.TenantId == tenantId
                    && (filter.UserId is null || entry.Actor.UserId == filter.UserId)
                    && (filter.EntityId is null || entry.EntityId == filter.EntityId)
                    && (filter.Channel is null || entry.Actor.Channel == filter.Channel)
                    && (filter.From is null || entry.At >= filter.From)
                    && (filter.Before is null || entry.At < filter.Before)
                    && (after is null || entry.At.UtcTicks < after.Ticks
                        || (entry.At.UtcTicks == after.Ticks && string.CompareOrdinal(entry.Id.ToString("N"), after.Id) < 0)))
                .OrderByDescending(entry => entry.At.UtcTicks)
                .ThenByDescending(entry => entry.Id.ToString("N"), StringComparer.Ordinal)
                .Take(limit + 1)];
        }

        string? next = null;
        if (matches.Count > limit)
        {
            matches.RemoveAt(limit);
            next = new HomeAuditCursor(matches[^1].At.UtcTicks, matches[^1].Id.ToString("N")).ToString();
        }

        return ValueTask.FromResult(new HomeAuditPage(matches, next));
    }

    /// <inheritdoc />
    public ValueTask<long> PurgeBeforeAsync(string tenantId, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<long>(_entries.RemoveAll(entry => entry.Actor.TenantId == tenantId && entry.At < before));
        }
    }
}
