using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Settings of the optional sweep that removes completed run-step idempotency rows. The sweep is off unless the host turns it
/// on: the rows hold the bounded result of a tool step, so what to keep and for how long is a decision of the host.
/// </summary>
public sealed record RunStepStoreCleanupOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Runs:StepStore";

    /// <summary>Whether the sweep runs. Configuration key <c>CleanupEnabled</c>; off by default.</summary>
    public bool Enabled { get; init; }

    /// <summary>How long a completed step is kept after it completed. Configuration key <c>RetentionDays</c>; 7 days by default.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(7);

    /// <summary>The time between two sweeps. Configuration key <c>CleanupIntervalMinutes</c>; 60 minutes by default.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Reads the options from the <c>Runs:StepStore</c> section and rejects values that are not positive.</summary>
    public static RunStepStoreCleanupOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        var defaults = new RunStepStoreCleanupOptions();
        var retentionDays = section.GetValue("RetentionDays", defaults.Retention.TotalDays);
        var intervalMinutes = section.GetValue("CleanupIntervalMinutes", defaults.Interval.TotalMinutes);
        if (!(retentionDays > 0))
        {
            throw new InvalidOperationException($"{SectionName}:RetentionDays must be greater than zero.");
        }

        if (!(intervalMinutes > 0))
        {
            throw new InvalidOperationException($"{SectionName}:CleanupIntervalMinutes must be greater than zero.");
        }

        return new RunStepStoreCleanupOptions
        {
            Enabled = section.GetValue("CleanupEnabled", false),
            Retention = TimeSpan.FromDays(retentionDays),
            Interval = TimeSpan.FromMinutes(intervalMinutes)
        };
    }
}
