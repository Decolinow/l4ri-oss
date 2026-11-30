namespace Lari.AI.Core.Status.Domain;

/// <summary>
/// What a storage statistics source is asked about: the tenant of the caller, whether the install-wide figures are wanted (only
/// for a caller that holds the platform permission), the time and the thresholds. A source that is not asked for the host part
/// must neither query nor return a host-scope metric, table, limit or note; one that is not asked for the tenant part
/// (<paramref name="IncludeTenant"/> is false: the install-wide part is collected once for every caller) must not read the tenant's data.
/// </summary>
public sealed record StorageStatisticsContext(
    string TenantId, bool IncludeHost, DateTimeOffset Now, StatusThresholds Thresholds, bool IncludeTenant = true);

/// <summary>States of a <see cref="StorageSourceStatistics"/>: <c>ok</c>, <c>partial</c>, <c>unavailable</c>, <c>notConfigured</c>.</summary>
public static class StorageSourceState
{
    /// <summary>The source answered completely.</summary>
    public const string Ok = "ok";
    /// <summary>The source answered only in part.</summary>
    public const string Partial = "partial";
    /// <summary>The source could not answer.</summary>
    public const string Unavailable = "unavailable";
    /// <summary>The source is not configured.</summary>
    public const string NotConfigured = "notConfigured";
}

/// <summary>Units of a <see cref="StorageMetric"/> and of a <see cref="StorageColumn"/>.</summary>
public static class StorageUnit
{
    /// <summary>A number of items.</summary>
    public const string Count = "count";
    /// <summary>A size in bytes.</summary>
    public const string Bytes = "bytes";
    /// <summary>A percentage.</summary>
    public const string Percent = "percent";
}

/// <summary>
/// What one source reports: generic cards and tables, so the screen renders a new source without a change. It carries names, counts,
/// sizes and times only: never a connection string, key or absolute path.
/// </summary>
public sealed record StorageSourceStatistics(
    string Key,
    string DisplayName,
    string State,
    StatusSeverity Severity,
    IReadOnlyList<StorageMetric> Totals,
    StorageLimit? Limit,
    IReadOnlyList<StorageTable> Tables,
    string? Note,
    long DurationMs)
{
    /// <summary>A source that cannot answer (a failed command, a timeout) or is not configured, with a one-line reason.</summary>
    public static StorageSourceStatistics Without(
        string key, string displayName, string state, string? note, StatusSeverity severity = StatusSeverity.Unknown, long durationMs = 0)
        => new(key, displayName, state, severity, [], null, [], note, durationMs);
}

/// <summary>One figure. <paramref name="Unit"/> is <c>count</c>, <c>bytes</c> or <c>percent</c>.</summary>
public sealed record StorageMetric(string Key, string Label, double Value, string Unit, StatusScope Scope);

/// <summary>A used-against-maximum pair (Redis memory against <c>maxmemory</c>, a volume). Install-wide unless <paramref name="Scope"/> says otherwise.</summary>
public sealed record StorageLimit(string Label, double Used, double Max, string Unit, StatusScope Scope = StatusScope.Host);

/// <summary>
/// A table of plain values (strings, numbers, booleans, dates as ISO text, null): never a driver type, so the answer serializes the same
/// for every backend. <paramref name="Truncated"/> is true when the source stopped at a cap.
/// </summary>
public sealed record StorageTable(
    string Key,
    string Title,
    IReadOnlyList<StorageColumn> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    bool Truncated,
    StatusScope Scope);

/// <summary>
/// A column of a <see cref="StorageTable"/>.
/// </summary>
/// <param name="Key">Key of the column in the rows.</param>
/// <param name="Label">Heading to show.</param>
/// <param name="Unit">Unit of the values (see <see cref="StorageUnit"/>); <c>null</c> for text.</param>
public sealed record StorageColumn(string Key, string Label, string? Unit);
