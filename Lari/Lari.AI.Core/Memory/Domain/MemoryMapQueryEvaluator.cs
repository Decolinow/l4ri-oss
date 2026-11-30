using System.Globalization;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// Applies a <see cref="MemoryMapQuery"/> to write entries that are already read, so every audit store answers the map queries
/// with the same rules: live writes only, the filters of the query, the order (timestamp descending, then memory id), the keyset
/// cursor and the grouping. A durable store narrows what it reads (tenant, user, live writes, the date range) and hands the rows
/// here; <see cref="MaximumScan"/> bounds how many rows one query reads.
/// </summary>
public static class MemoryMapQueryEvaluator
{
    /// <summary>The most write entries one map query reads from a durable store before the filters of this evaluator apply.</summary>
    public const int MaximumScan = 5_000;

    /// <summary>Whether the entry is a write that has not been deleted and names a memory.</summary>
    public static bool IsLiveWrite(MemoryAuditEntry entry)
        => entry.Action == MemoryAuditAction.Write
            && entry.DeletedAt is null
            && !string.IsNullOrWhiteSpace(entry.MemoryId);

    /// <summary>The live writes that match every filter of <paramref name="query"/> (the cursor and limit are not applied), newest first.</summary>
    public static IEnumerable<MemoryAuditEntry> Filter(IEnumerable<MemoryAuditEntry> entries, string tenantId, MemoryMapQuery query)
    {
        var needle = query.Text?.Trim();
        var tags = (query.Tags ?? []).Select(NormaliseTag).Where(tag => tag.Length > 0).ToArray();
        return entries
            .Where(entry => IsLiveWrite(entry)
                && entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(query.UserId) || entry.UserId.Equals(query.UserId, StringComparison.Ordinal))
                && (query.AgentId is null || entry.AgentId?.Value == query.AgentId)
                && (string.IsNullOrWhiteSpace(query.Category)
                    || string.Equals(entry.Category, query.Category.Trim(), StringComparison.OrdinalIgnoreCase))
                && (query.From is null || entry.Timestamp >= query.From)
                && (query.To is null || entry.Timestamp <= query.To)
                && tags.All(tag => entry.Tags?.Contains(tag, StringComparer.Ordinal) == true)
                && (string.IsNullOrEmpty(needle)
                    || entry.Detail.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || (entry.Tags?.Any(tag => tag.Contains(needle, StringComparison.OrdinalIgnoreCase)) ?? false)))
            .OrderByDescending(entry => entry.Timestamp)
            .ThenBy(entry => entry.MemoryId, StringComparer.Ordinal);
    }

    /// <summary>
    /// Applies the query to the entries: filters, newest-first order, the keyset cursor and the limit. <paramref name="scanTruncated"/> is passed through to the page.
    /// </summary>
    public static MemoryMapPage Query(
        IEnumerable<MemoryAuditEntry> entries, string tenantId, MemoryMapQuery query, bool scanTruncated = false)
    {
        var limit = Math.Clamp(query.Limit, 1, MemoryMapQuery.MaximumLimit);
        var matches = Filter(entries, tenantId, query);
        if (query.After is { } after)
        {
            matches = matches.Where(entry => entry.Timestamp < after.Timestamp
                || (entry.Timestamp == after.Timestamp
                    && string.CompareOrdinal(entry.MemoryId, after.MemoryId) > 0));
        }

        var page = matches.Take(limit + 1).ToList();
        var more = page.Count > limit;
        if (more)
        {
            page.RemoveAt(page.Count - 1);
        }

        var last = page.Count > 0 ? page[^1] : null;
        return new MemoryMapPage(
            page,
            more && last is not null ? new MemoryMapCursor(last.Timestamp, last.MemoryId!) : null,
            more,
            scanTruncated);
    }

    /// <summary>
    /// Counts the live memories that match the query, grouped by <paramref name="by"/>. <paramref name="scanTruncated"/> is passed through to the result.
    /// </summary>
    public static MemoryMapGroupResult Count(
        IEnumerable<MemoryAuditEntry> entries, string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, bool scanTruncated = false)
    {
        var matches = Filter(entries, tenantId, query);
        IEnumerable<string> Keys(MemoryAuditEntry entry) => by switch
        {
            MemoryMapGroupBy.Category => [string.IsNullOrWhiteSpace(entry.Category) ? "uncategorised" : entry.Category.Trim().ToLowerInvariant()],
            MemoryMapGroupBy.Agent => [entry.AgentId?.Value.ToString() ?? "none"],
            MemoryMapGroupBy.Tag => entry.Tags ?? [],
            MemoryMapGroupBy.Day => [PeriodKey(entry.Timestamp, MemoryMapGroupBy.Day)],
            MemoryMapGroupBy.Week => [PeriodKey(entry.Timestamp, MemoryMapGroupBy.Week)],
            MemoryMapGroupBy.Month => [PeriodKey(entry.Timestamp, MemoryMapGroupBy.Month)],
            MemoryMapGroupBy.User => [entry.UserId],
            _ => []
        };

        var groups = matches
            .SelectMany(Keys)
            .GroupBy(key => key, StringComparer.Ordinal)
            .Select(group => new MemoryMapGroup(group.Key, group.Count()))
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToArray();
        return new MemoryMapGroupResult(groups, scanTruncated);
    }

    /// <summary>The key of the period a timestamp falls in: <c>2026-11-20</c>, the Monday of its week, or <c>2026-11</c>.</summary>
    public static string PeriodKey(DateTimeOffset timestamp, MemoryMapGroupBy period)
    {
        var utc = timestamp.UtcDateTime;
        switch (period)
        {
            case MemoryMapGroupBy.Day:
                return utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case MemoryMapGroupBy.Week:
                var monday = utc.Date.AddDays(-(((int)utc.DayOfWeek + 6) % 7));
                return monday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            default:
                return utc.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Lower case, spaces to dashes, trimmed.</summary>
    public static string NormaliseTag(string tag)
        => string.Join('-', (tag ?? string.Empty).Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
