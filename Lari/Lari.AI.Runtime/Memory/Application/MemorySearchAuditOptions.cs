using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>What the memory search audit records for a search.</summary>
public enum MemorySearchAuditMode
{
    /// <summary>One entry per search with the hash and length of the query, never its text. The default.</summary>
    Hash = 0,

    /// <summary>No entry for a search; writes and erasures are still audited.</summary>
    Off = 1
}

/// <summary>
/// Configuration of the memory search audit (<c>Memory:SearchAudit:Mode</c> and <c>Memory:SearchAudit:RetentionDays</c>).
/// </summary>
public sealed record MemorySearchAuditOptions
{
    /// <summary>The default retention of a search entry, in days.</summary>
    public const int DefaultRetentionDays = 90;

    /// <summary>What a search records. Default <see cref="MemorySearchAuditMode.Hash"/>.</summary>
    public MemorySearchAuditMode Mode { get; init; } = MemorySearchAuditMode.Hash;

    /// <summary>How many days a search entry is kept before the retention sweep deletes it. At least 1; default 90.</summary>
    public int RetentionDays { get; init; } = DefaultRetentionDays;

    /// <summary>The retention as a time span, with the days raised to at least 1.</summary>
    public TimeSpan Retention => TimeSpan.FromDays(Math.Max(1, RetentionDays));

    /// <summary>Reads the options; an unknown mode keeps the default and a retention below 1 day is raised to 1.</summary>
    public static MemorySearchAuditOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var mode = Enum.TryParse<MemorySearchAuditMode>(configuration["Memory:SearchAudit:Mode"], ignoreCase: true, out var parsed)
            ? parsed
            : MemorySearchAuditMode.Hash;
        return new MemorySearchAuditOptions
        {
            Mode = mode,
            RetentionDays = Math.Max(1, configuration.GetValue("Memory:SearchAudit:RetentionDays", DefaultRetentionDays))
        };
    }
}
