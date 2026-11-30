using System.Globalization;

namespace Lari.AI.Core.Status.Domain;

/// <summary>The rows one tenant has in one dataset of a database (the usage ledger, the runs, the chat sessions).</summary>
/// <param name="Key"><c>ledger</c>, <c>runs</c> or <c>sessions</c>.</param>
/// <param name="Rows">Rows of the tenant.</param>
/// <param name="Oldest">Timestamp of the oldest row, null when there is none.</param>
/// <param name="PerDay">Rows by UTC day; a day without rows may be absent.</param>
public sealed record TenantDatasetFigures(
    string Key,
    string Label,
    long Rows,
    DateTimeOffset? Oldest,
    IReadOnlyDictionary<DateOnly, long> PerDay);

/// <summary>
/// Turns the per-tenant dataset figures of a database into the metrics and tables of a storage card, the same way for every backend: the
/// persistence sources only read the figures, so the MongoDB and PostgreSQL cards cannot drift apart.
/// </summary>
public static class StorageTenantActivity
{
    /// <summary>Days of growth shown, today included.</summary>
    public const int GrowthDays = 14;

    /// <summary>Key of the usage ledger dataset.</summary>
    public const string LedgerKey = "ledger";
    /// <summary>Key of the runs dataset.</summary>
    public const string RunsKey = "runs";
    /// <summary>Key of the chat sessions dataset.</summary>
    public const string SessionsKey = "sessions";

    /// <summary>The label of a dataset key, the same in every backend.</summary>
    public static string LabelOf(string key) => key switch
    {
        LedgerKey => "Usage ledger rows",
        RunsKey => "Runs",
        SessionsKey => "Chat sessions",
        _ => key
    };

    /// <summary>The first day of the growth window for <paramref name="today"/> (UTC).</summary>
    public static DateOnly WindowStart(DateOnly today) => today.AddDays(-(GrowthDays - 1));

    /// <summary>Builds one count metric per dataset.</summary>
    public static IReadOnlyList<StorageMetric> Metrics(IReadOnlyList<TenantDatasetFigures> datasets)
        => datasets
            .Select(dataset => new StorageMetric($"{dataset.Key}Rows", dataset.Label, dataset.Rows, StorageUnit.Count, StatusScope.Tenant))
            .ToArray();

    /// <summary>
    /// The growth table (one row per day, <see cref="GrowthDays"/> rows, the oldest day first, a column per dataset) and the table of the
    /// oldest row of each dataset.
    /// </summary>
    public static IReadOnlyList<StorageTable> Tables(IReadOnlyList<TenantDatasetFigures> datasets, DateOnly today)
    {
        var start = WindowStart(today);
        var columns = new List<StorageColumn> { new("day", "Day", null) };
        columns.AddRange(datasets.Select(dataset => new StorageColumn(dataset.Key, dataset.Label, StorageUnit.Count)));

        var rows = new List<IReadOnlyDictionary<string, object?>>(GrowthDays);
        for (var offset = 0; offset < GrowthDays; offset++)
        {
            var day = start.AddDays(offset);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
            foreach (var dataset in datasets)
            {
                row[dataset.Key] = dataset.PerDay.TryGetValue(day, out var count) ? count : 0L;
            }

            rows.Add(row);
        }

        var oldest = datasets.Select(dataset => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["dataset"] = dataset.Label,
            ["oldest"] = dataset.Oldest?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        }).ToArray();

        return
        [
            new StorageTable("growthPerDay", $"Rows per day (last {GrowthDays} days)", columns, rows, Truncated: false, StatusScope.Tenant),
            new StorageTable(
                "oldestRows", "Oldest row of the tenant",
                [new StorageColumn("dataset", "Dataset", null), new StorageColumn("oldest", "Oldest day", null)],
                oldest, Truncated: false, StatusScope.Tenant)
        ];
    }

    /// <summary>The state and note of a source whose host part failed after the tenant part was read.</summary>
    public const string HostPartFailedNote = "The install-wide figures could not be read.";

    /// <summary>The note of a source that could not read anything.</summary>
    public const string CouldNotReadNote = "The statistics could not be read.";

    /// <summary>The note of a source whose command ran over the timeout.</summary>
    public const string TimedOutNote = "The statistics did not answer in time.";
}
