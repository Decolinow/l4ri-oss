using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Analytics.Parquet.Configuration;

/// <summary>
/// Settings of the Parquet usage export, read from <c>Billing:Export</c> (environment <c>Billing__Export__*</c>). A value outside
/// its range is a configuration error that stops the host at startup, with the key in the message. The secret is validated but
/// never echoed in a message.
/// </summary>
public sealed class UsageExportOptions
{
    /// <summary>The configuration section the options are read from, <c>Billing:Export</c>.</summary>
    public const string ConfigurationSection = "Billing:Export";

    /// <summary>The compression names <see cref="Compression"/> accepts.</summary>
    public static readonly IReadOnlyList<string> CompressionNames = ["snappy", "zstd"];

    /// <summary>The least characters <see cref="UserKeySecret"/> has when the export is enabled.</summary>
    public const int MinSecretLength = 32;

    /// <summary>Whether the host runs the export. A tenant must also enable the module.</summary>
    public bool Enabled { get; set; }

    /// <summary>The datasets exported, in the order the three names appear (never empty, no duplicates). Default all three.</summary>
    public IReadOnlyList<UsageExportDataset> Datasets { get; set; } = [UsageExportDataset.Ledger, UsageExportDataset.Generation, UsageExportDataset.Rollup];

    /// <summary>The UTC time of day (<c>HH:mm</c>) after which the scheduled run exports the tenants that were not exported today. Default 02:30.</summary>
    public TimeOnly Schedule { get; set; } = new(2, 30);

    /// <summary>The Parquet compression: <c>snappy</c> (default) or <c>zstd</c>.</summary>
    public string Compression { get; set; } = "snappy";

    /// <summary>The most rows of one day and dataset in one file (1,000 to 5,000,000). Default 250,000.</summary>
    public int MaxRowsPerFile { get; set; } = 250_000;

    /// <summary>The relative key prefix of every exported file. Default <c>usage</c>.</summary>
    public string Prefix { get; set; } = "usage";

    /// <summary>
    /// The folder where each file is built before it is handed to the storage provider (Parquet needs a seekable stream). Absolute, or
    /// relative to the agent workspace root; empty means <c>.lari-system/export-tmp</c> under the workspace root.
    /// </summary>
    public string? TempPath { get; set; }

    /// <summary>The operator's secret for the HMAC of the user keys (at least 32 characters when the export is enabled). Never logged.</summary>
    public string? UserKeySecret { get; set; }

    /// <summary>How long after midnight UTC a day stays open (0 to 1440); the value of <c>Billing:Analytics:Rollups:GraceMinutes</c>, default 60.</summary>
    public int GraceMinutes { get; set; } = 60;

    /// <summary>The workspace root the relative <see cref="TempPath"/> is resolved against, set by <see cref="FromConfiguration"/>.</summary>
    public string WorkspaceRoot { get; set; } = string.Empty;

    /// <summary>The folder the export builds its temporary files in (full path).</summary>
    public string ResolveTempPath()
    {
        var root = string.IsNullOrWhiteSpace(WorkspaceRoot) ? Path.Combine(Directory.GetCurrentDirectory(), "workspace") : WorkspaceRoot;
        if (string.IsNullOrWhiteSpace(TempPath))
        {
            return Path.GetFullPath(Path.Combine(root, ".lari-system", "export-tmp"));
        }

        return Path.GetFullPath(Path.IsPathRooted(TempPath) ? TempPath : Path.Combine(root, TempPath));
    }

    /// <summary>
    /// Builds and validates the options from configuration. Keys are read under <c>Billing:Export</c>: <c>Enabled</c>, <c>Datasets</c> (comma list of <c>ledger</c>, <c>generation</c>, <c>rollup</c>),
    /// <c>Schedule</c> (<c>HH:mm</c>), <c>Compression</c>, <c>MaxRowsPerFile</c>, <c>Prefix</c>, <c>TempPath</c> and <c>UserKeySecret</c>, plus <c>Billing:Analytics:Rollups:GraceMinutes</c>; blank values keep the defaults.
    /// The workspace root for a relative temp path comes from <c>Agent:WorkspaceDirectory</c> (relative to <c>Agent:WorkingDirectory</c> or the current directory; default <c>workspace</c>).
    /// </summary>
    /// <param name="configuration">The configuration to read; when <see langword="null"/> the defaults are validated and returned.</param>
    /// <returns>The validated options.</returns>
    /// <exception cref="InvalidOperationException">A value is not a number, a boolean, a time or a known name, or is outside its range; the message names the key.</exception>
    public static UsageExportOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new UsageExportOptions();
        if (configuration is null)
        {
            return options.Validate();
        }

        options.WorkspaceRoot = ResolveWorkspaceRoot(configuration);
        options.Enabled = ReadBool(configuration, "Enabled", options.Enabled);
        options.Datasets = ParseDatasets(Read(configuration, "Datasets")) ?? options.Datasets;
        options.Schedule = ParseSchedule(Read(configuration, "Schedule")) ?? options.Schedule;
        options.Compression = (Read(configuration, "Compression") ?? options.Compression).ToLowerInvariant();
        options.MaxRowsPerFile = ReadInt(configuration, "MaxRowsPerFile", options.MaxRowsPerFile);
        options.Prefix = Read(configuration, "Prefix") ?? options.Prefix;
        options.TempPath = Read(configuration, "TempPath");
        options.UserKeySecret = configuration[$"{ConfigurationSection}:UserKeySecret"];
        var grace = configuration["Billing:Analytics:Rollups:GraceMinutes"];
        if (!string.IsNullOrWhiteSpace(grace))
        {
            options.GraceMinutes = int.TryParse(grace, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                ? minutes
                : throw new InvalidOperationException($"Billing:Analytics:Rollups:GraceMinutes must be a whole number, but is '{grace}'.");
        }

        return options.Validate();
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key of the first value that is not valid.</summary>
    public UsageExportOptions Validate()
    {
        if (Datasets.Count == 0 || Datasets.Distinct().Count() != Datasets.Count)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:Datasets must list ledger, generation and rollup at least once and without duplicates.");
        }

        if (!CompressionNames.Contains(Compression, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"{ConfigurationSection}:Compression must be one of {string.Join(", ", CompressionNames)}, but is '{Compression}'.");
        }

        if (MaxRowsPerFile is < 1000 or > 5_000_000)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:MaxRowsPerFile must be between 1000 and 5000000, but is {MaxRowsPerFile}.");
        }

        if (GraceMinutes is < 0 or > 1440)
        {
            throw new InvalidOperationException($"Billing:Analytics:Rollups:GraceMinutes must be between 0 and 1440, but is {GraceMinutes}.");
        }

        ValidatePrefix(Prefix);
        if (TempPath is not null && TempPath.Contains('\0'))
        {
            throw new InvalidOperationException($"{ConfigurationSection}:TempPath is not a valid path.");
        }

        if (Enabled && (UserKeySecret is null || UserKeySecret.Length < MinSecretLength))
        {
            throw new InvalidOperationException(
                $"{ConfigurationSection}:UserKeySecret must be set to at least {MinSecretLength} characters when {ConfigurationSection}:Enabled is true.");
        }

        return this;
    }

    private static void ValidatePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix.Length > 64)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:Prefix must be 1 to 64 characters.");
        }

        foreach (var segment in prefix.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".."
                || !segment.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
            {
                throw new InvalidOperationException(
                    $"{ConfigurationSection}:Prefix must be a relative key prefix of segments made of letters, digits, '.', '_' and '-' (no '.' or '..' segment), but is '{prefix}'.");
            }
        }
    }

    /// <summary>Parses a comma list of dataset names; null for a blank text, an exception for an unknown name.</summary>
    public static IReadOnlyList<UsageExportDataset>? ParseDatasets(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parsed = new List<UsageExportDataset>();
        foreach (var name in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<UsageExportDataset>(name, ignoreCase: true, out var dataset) || !Enum.IsDefined(dataset) || char.IsDigit(name[0]))
            {
                throw new InvalidOperationException($"{ConfigurationSection}:Datasets has the unknown dataset '{name}'; use ledger, generation or rollup.");
            }

            parsed.Add(dataset);
        }

        return parsed;
    }

    private static TimeOnly? ParseSchedule(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : throw new InvalidOperationException($"{ConfigurationSection}:Schedule must be a 24-hour UTC time as HH:mm, but is '{text}'.");
    }

    private static string ResolveWorkspaceRoot(IConfiguration configuration)
    {
        var workingDirectory = Path.GetFullPath(configuration["Agent:WorkingDirectory"] ?? Directory.GetCurrentDirectory());
        var configured = configuration["Agent:WorkspaceDirectory"];
        return Path.GetFullPath(
            string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(workingDirectory, "workspace")
                : Path.IsPathRooted(configured) ? configured : Path.Combine(workingDirectory, configured));
    }

    private static string? Read(IConfiguration configuration, string key)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
    {
        var text = Read(configuration, key);
        return text is null
            ? fallback
            : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number, but is '{text}'.");
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool fallback)
    {
        var text = Read(configuration, key);
        return text is null
            ? fallback
            : bool.TryParse(text, out var value)
                ? value
                : throw new InvalidOperationException($"{ConfigurationSection}:{key} must be true or false, but is '{text}'.");
    }
}
