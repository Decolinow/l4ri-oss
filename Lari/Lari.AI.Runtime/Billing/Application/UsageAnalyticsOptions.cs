using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Settings of the usage report and of the daily rollup job, read from <c>Billing:Analytics</c> (environment
/// <c>Billing__Analytics__*</c>). A value outside its range is a configuration error that stops the host at startup, with the
/// key in the message (like <c>ModelCallTelemetryOptions.Validate</c>).
/// </summary>
public sealed class UsageAnalyticsOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Billing:Analytics";

    /// <summary>Default for <see cref="MaxLedgerRows"/>.</summary>
    public const long DefaultMaxLedgerRows = 5_000_000;

    /// <summary>
    /// The most ledger rows the fallback fold of a store without in-database aggregation reads for one report range (a positive
    /// integer). It is not a cap of MongoDB and PostgreSQL, which aggregate inside the database.
    /// </summary>
    public long MaxLedgerRows { get; set; } = DefaultMaxLedgerRows;

    /// <summary>
    /// Whether the rollup job runs and the report and the budgets read rolled days. The package that introduces the job ships it off; it
    /// is switched on by default once the benchmark has shown the targets.
    /// </summary>
    public bool RollupsEnabled { get; set; }

    /// <summary>How long after midnight UTC a day stays open, so late rows of the day are in before it is rolled (0 to 1440). Default 60.</summary>
    public int GraceMinutes { get; set; } = 60;

    /// <summary>How many of the newest closed days are rolled again on every pass (0 to 30). Default 2.</summary>
    public int RecomputeDays { get; set; } = 2;

    /// <summary>How many of the newest closed days the verification compares with the row counts of the raw stores (1 to 90). Default 30.</summary>
    public int VerifyDays { get; set; } = 30;

    /// <summary>How often the verification runs, in hours (1 to 168). Default 6.</summary>
    public int VerifyIntervalHours { get; set; } = 6;

    /// <summary>The most days one pass rolls per tenant (1 to 400); a longer backlog continues on the next pass, newest first. Default 30.</summary>
    public int MaxDaysPerPass { get; set; } = 30;

    /// <summary>How often the job visits the tenants, in minutes (1 to 1440). Default 15.</summary>
    public int PassIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Raw rows older than this many days are deleted from the ledger and the generation store once they are rolled up and exported
    /// (<c>Billing:Analytics:Retention:RawDays</c>). 0 (the default) keeps every raw row. Otherwise at least <see cref="VerifyDays"/> + 1 and at
    /// least <see cref="RecomputeDays"/> + the grace window in days + 1, so the days the job still verifies and rolls again are never purged.
    /// A value above 0 needs the daily rollups, and the Parquet export of the ledger and the generation rows
    /// (<c>Billing:Export:Enabled=true</c> with both datasets), because a day is deleted only when its export exists.
    /// </summary>
    public int RetentionRawDays { get; set; }

    /// <summary>How many rows one delete statement of the retention removes (100 to 50000). Default 5000.</summary>
    public int RetentionBatchSize { get; set; } = 5000;

    /// <summary>
    /// Whether <c>Billing:Export:Enabled</c> is on and <c>Billing:Export:Datasets</c> contains <c>ledger</c> and <c>generation</c>; read by
    /// <see cref="FromConfiguration"/> so the retention can refuse to start without the export. Set by hand in tests.
    /// </summary>
    public bool RetentionExportAvailable { get; set; }

    /// <summary>
    /// Binds the <c>Billing:Analytics</c> section; the defaults when the configuration is <c>null</c>.
    /// </summary>
    public static UsageAnalyticsOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new UsageAnalyticsOptions();
        if (configuration is null)
        {
            return options.Validate();
        }

        options.MaxLedgerRows = ReadLong(configuration, "MaxLedgerRows", options.MaxLedgerRows);
        options.RollupsEnabled = ReadBool(configuration, "Rollups:Enabled", options.RollupsEnabled);
        options.GraceMinutes = ReadInt(configuration, "Rollups:GraceMinutes", options.GraceMinutes);
        options.RecomputeDays = ReadInt(configuration, "Rollups:RecomputeDays", options.RecomputeDays);
        options.VerifyDays = ReadInt(configuration, "Rollups:VerifyDays", options.VerifyDays);
        options.VerifyIntervalHours = ReadInt(configuration, "Rollups:VerifyIntervalHours", options.VerifyIntervalHours);
        options.MaxDaysPerPass = ReadInt(configuration, "Rollups:MaxDaysPerPass", options.MaxDaysPerPass);
        options.PassIntervalMinutes = ReadInt(configuration, "Rollups:PassIntervalMinutes", options.PassIntervalMinutes);
        options.RetentionRawDays = ReadInt(configuration, "Retention:RawDays", options.RetentionRawDays);
        options.RetentionBatchSize = ReadInt(configuration, "Retention:BatchSize", options.RetentionBatchSize);
        options.RetentionExportAvailable = ExportCoversRawRows(configuration);
        return options.Validate();
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key of the first value outside its range.</summary>
    public UsageAnalyticsOptions Validate()
    {
        if (MaxLedgerRows < 1)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:MaxLedgerRows must be a positive integer, but is {MaxLedgerRows}.");
        }

        Range(GraceMinutes, 0, 1440, "Rollups:GraceMinutes");
        Range(RecomputeDays, 0, 30, "Rollups:RecomputeDays");
        Range(VerifyDays, 1, 90, "Rollups:VerifyDays");
        Range(VerifyIntervalHours, 1, 168, "Rollups:VerifyIntervalHours");
        Range(MaxDaysPerPass, 1, 400, "Rollups:MaxDaysPerPass");
        Range(PassIntervalMinutes, 1, 1440, "Rollups:PassIntervalMinutes");
        Range(RetentionBatchSize, 100, 50_000, "Retention:BatchSize");
        if (RetentionRawDays != 0)
        {
            var graceDays = (GraceMinutes + 1439) / 1440;
            var least = Math.Max(VerifyDays + 1, RecomputeDays + graceDays + 1);
            if (RetentionRawDays < least || RetentionRawDays > 36_500)
            {
                throw new InvalidOperationException(
                    $"{ConfigurationSection}:Retention:RawDays must be 0 (keep every raw row) or between {least} and 36500 with the current Rollups settings "
                    + $"(at least VerifyDays + 1 and RecomputeDays + grace days + 1), but is {RetentionRawDays}.");
            }

            if (!RollupsEnabled)
            {
                throw new InvalidOperationException(
                    $"{ConfigurationSection}:Retention:RawDays is above 0 but {ConfigurationSection}:Rollups:Enabled is false: raw-row retention needs the daily rollups.");
            }

            if (!RetentionExportAvailable)
            {
                throw new InvalidOperationException(
                    $"{ConfigurationSection}:Retention:RawDays is above 0: raw-row retention needs the usage export (Billing:Export:Enabled=true and Billing:Export:Datasets containing ledger and generation).");
            }
        }

        return this;
    }

    private static bool ExportCoversRawRows(IConfiguration configuration)
    {
        var enabled = configuration["Billing:Export:Enabled"];
        if (string.IsNullOrWhiteSpace(enabled))
        {
            return false;
        }

        if (!bool.TryParse(enabled, out var on))
        {
            throw new InvalidOperationException($"Billing:Export:Enabled must be true or false, but is '{enabled}'.");
        }

        if (!on)
        {
            return false;
        }

        var text = configuration["Billing:Export:Datasets"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return true; // the default is all three datasets
        }

        var names = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(name => name.ToLowerInvariant()).ToHashSet();
        return names.Contains("ledger") && names.Contains("generation");
    }

    private static void Range(int value, int min, int max, string key)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be between {min} and {max}, but is {value}.");
        }
    }

    private static long ReadLong(IConfiguration configuration, string key, long fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number, but is '{text}'.");
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number, but is '{text}'.");
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return bool.TryParse(text, out var value)
            ? value
            : throw new InvalidOperationException($"{ConfigurationSection}:{key} must be true or false, but is '{text}'.");
    }
}
