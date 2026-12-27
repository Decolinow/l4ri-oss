using System.Globalization;
using Lari.AI.Analytics.Parquet.Schemas;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Analytics.Parquet.Keys;

/// <summary>
/// The logical storage keys of the export (the storage layer adds the base path and the tenant folder):
/// <c>&lt;prefix&gt;/v1/dataset=ledger/date=2026-11-25/part-v2-000001.parquet</c> and <c>&lt;prefix&gt;/v1/_manifest/date=2026-11-25.json</c>.
/// The names are deterministic, so a second run of the same manifest version writes the same keys again; the parts carry the manifest version
/// (<c>v2</c>), so an export of a later version never overwrites a file the current manifest still lists.
/// </summary>
public static class UsageExportKeys
{
    /// <summary>The folder of one dataset and day, with a trailing slash (the listing prefix of its parts).</summary>
    public static string DayFolder(string prefix, UsageExportDataset dataset, DateOnly day)
        => $"{Root(prefix)}/dataset={UsageParquetSchema.DatasetName(dataset)}/date={Date(day)}/";

    /// <summary>The key of part <paramref name="partNumber"/> (1-based) of a dataset and day, written for the manifest of version <paramref name="manifestVersion"/>.</summary>
    public static string Part(string prefix, UsageExportDataset dataset, DateOnly day, int manifestVersion, int partNumber)
        => $"{DayFolder(prefix, dataset, day)}part-v{manifestVersion.ToString(CultureInfo.InvariantCulture)}-{partNumber.ToString("D6", CultureInfo.InvariantCulture)}.parquet";

    /// <summary>The key of the manifest of a day.</summary>
    public static string Manifest(string prefix, DateOnly day)
        => $"{Root(prefix)}/_manifest/date={Date(day)}.json";

    /// <summary>True for a key that is a part file of <see cref="DayFolder"/> (what a leftover clean-up may delete).</summary>
    public static bool IsPartKey(string key)
        => key.Contains("/part-", StringComparison.Ordinal) && key.EndsWith(".parquet", StringComparison.Ordinal);

    private static string Root(string prefix) => $"{prefix.Trim('/')}/{UsageParquetSchema.VersionSegment}";

    private static string Date(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
