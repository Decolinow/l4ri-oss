namespace Lari.AI.Core.Memory.Domain;

/// <summary>Keyset position of the map query: the (timestamp, memory id) of the last row of the previous page.</summary>
public sealed record MemoryMapCursor(DateTimeOffset Timestamp, string MemoryId);

/// <summary>
/// A query of the live memories of one user (or, for a grouped count, of the tenant) over the write entries of the audit store:
/// no window of the newest N entries, a keyset cursor instead.
/// </summary>
public sealed record MemoryMapQuery(
    string? UserId,
    Guid? AgentId = null,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    string? Text = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Limit = 300,
    MemoryMapCursor? After = null)
{
    /// <summary>Largest page a map query may ask for.</summary>
    public const int MaximumLimit = 300;
}

/// <param name="Items">The page, newest first.</param>
/// <param name="Next">The cursor of the next page, or null on the last one.</param>
/// <param name="Truncated">Whether more rows match than this page holds.</param>
/// <param name="ScanTruncated">Whether a durable store stopped reading at <see cref="MemoryMapQueryEvaluator.MaximumScan"/> rows before the in-memory filters applied, so filters on tags, agent or text may have missed older memories.</param>
public sealed record MemoryMapPage(IReadOnlyList<MemoryAuditEntry> Items, MemoryMapCursor? Next, bool Truncated, bool ScanTruncated = false);

/// <summary>A grouped count; <see cref="Truncated"/> is true when the counts cover only the newest rows the store read.</summary>
public sealed record MemoryMapGroupResult(IReadOnlyList<MemoryMapGroup> Groups, bool Truncated = false);

/// <summary>What a grouped count groups the live memories by.</summary>
public enum MemoryMapGroupBy
{
    /// <summary>The memory category.</summary>
    Category,
    /// <summary>The agent that wrote the memory.</summary>
    Agent,
    /// <summary>Each tag of the memory.</summary>
    Tag,
    /// <summary>The day the memory was written.</summary>
    Day,
    /// <summary>The week the memory was written.</summary>
    Week,
    /// <summary>The month the memory was written.</summary>
    Month,
    /// <summary>The user the memory belongs to.</summary>
    User
}

/// <summary>One group of a grouped count: the key (a category, an agent id, a tag, a period start, a user id) and how many live memories it holds.</summary>
public sealed record MemoryMapGroup(string Key, int Count);
