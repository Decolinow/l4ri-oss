using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Settings of the sweep that removes idle conversations, old finished runs and old run events (the stored conversation text, tool
/// arguments and tool results). The usage ledger that bills the runs is a separate store and is never touched. The sweep is on by
/// default with a retention of 180 days, which a tenant can override. A value that cannot be read stops the host at startup, so a
/// typing mistake never deletes data.
/// </summary>
public sealed record RunHistoryRetentionOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Runs:Retention";

    /// <summary>The number of rows removed per store call, so one sweep never holds a long lock. 500 by default.</summary>
    public const int DefaultBatchSize = 500;

    /// <summary>Whether the sweep runs. Configuration key <c>Enabled</c>; on by default.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>How long conversations, finished runs and run events are kept. Configuration key <c>RetentionDays</c>; 180 days by default.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(180);

    /// <summary>
    /// The retention of single tenants, by tenant id; <c>null</c> keeps that tenant's data forever. Configuration keys
    /// <c>Tenants:{tenantId}:RetentionDays</c> and <c>Tenants:{tenantId}:Enabled</c>.
    /// </summary>
    public IReadOnlyDictionary<string, TimeSpan?> Tenants { get; init; } = new Dictionary<string, TimeSpan?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The time between two sweeps. Configuration key <c>CleanupIntervalMinutes</c>; 360 minutes by default.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>The rows removed per store call. Configuration key <c>BatchSize</c>; 500 by default.</summary>
    public int BatchSize { get; init; } = DefaultBatchSize;

    /// <summary>The retention of a tenant, or <c>null</c> when its data is kept forever.</summary>
    public TimeSpan? RetentionFor(string tenantId) => Tenants.TryGetValue(tenantId, out var value) ? value : Retention;

    /// <summary>
    /// Reads the options from the <c>Runs:Retention</c> section and rejects unknown keys, values that are not positive and a
    /// retention shorter than one day.
    /// </summary>
    public static RunHistoryRetentionOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        RejectUnknownKeys(section, "Enabled", "RetentionDays", "CleanupIntervalMinutes", "BatchSize", "Tenants");
        RejectText(section);
        RejectText(section.GetSection("Tenants"));
        RejectEmptySwitch(section);
        var defaults = new RunHistoryRetentionOptions();
        var retention = ReadDays(section) ?? defaults.Retention;
        var intervalMinutes = ReadPositive(section, "CleanupIntervalMinutes") ?? defaults.Interval.TotalMinutes;
        var batchSize = section.GetValue("BatchSize", defaults.BatchSize);
        if (batchSize <= 0)
        {
            throw new InvalidOperationException($"{SectionName}:BatchSize must be greater than zero.");
        }

        var tenants = new Dictionary<string, TimeSpan?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in section.GetSection("Tenants").GetChildren())
        {
            RejectText(tenant);
            RejectUnknownKeys(tenant, "Enabled", "RetentionDays");
            RejectEmptySwitch(tenant);
            var days = ReadDays(tenant);
            tenants[tenant.Key] = tenant.GetValue("Enabled", true) ? days ?? retention : null;
        }

        return new RunHistoryRetentionOptions
        {
            Enabled = section.GetValue("Enabled", defaults.Enabled),
            Retention = retention,
            Tenants = tenants,
            Interval = TimeSpan.FromMinutes(intervalMinutes),
            BatchSize = batchSize
        };
    }

    private static TimeSpan? ReadDays(IConfigurationSection section)
        => ReadPositive(section, "RetentionDays") switch
        {
            null => null,
            >= 1 and var days => TimeSpan.FromDays(days),
            // A fraction of a day is a mistake of unit, and would remove almost everything on the first sweep.
            _ => throw new InvalidOperationException($"{section.Path}:RetentionDays must be at least 1.")
        };

    // An empty value is as wrong as a word: the default retention must not stand in for what was meant to be written.
    private static double? ReadPositive(IConfigurationSection section, string key)
    {
        var text = section[key];
        if (text is null)
        {
            return null;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 && value <= 36_500_000
            ? value
            : throw new InvalidOperationException($"{section.Path}:{key} must be a number greater than zero.");
    }

    // "Tenants:acme": "365" would otherwise be read as a tenant with no settings, and its data removed at the shorter default.
    private static void RejectText(IConfigurationSection section)
    {
        if (!string.IsNullOrEmpty(section.Value))
        {
            throw new InvalidOperationException($"{section.Path} must hold settings, not a value.");
        }
    }

    // The binder reads an empty switch as not written, which would turn the sweep on.
    private static void RejectEmptySwitch(IConfigurationSection section)
    {
        if (section["Enabled"] is { } text && !bool.TryParse(text, out _))
        {
            throw new InvalidOperationException($"{section.Path}:Enabled must be true or false.");
        }
    }

    private static void RejectUnknownKeys(IConfigurationSection section, params string[] known)
    {
        foreach (var child in section.GetChildren())
        {
            if (!known.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{section.Path}:{child.Key} is not a retention setting.");
            }
        }
    }
}
