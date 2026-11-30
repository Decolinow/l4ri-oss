using System.Diagnostics;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Statistics;

/// <summary>
/// The MongoDB card of the Storage and health view. The tenant part counts the rows of the tenant in the usage ledger, the runs and the
/// chat sessions with their growth per day (served by the tenant and timestamp indexes); the host part reads <c>dbStats</c> and the five
/// biggest collections from <c>$collStats</c>. Every command carries a timeout (<see cref="DefaultCommandTimeout"/>); a failure becomes an
/// <c>unavailable</c> card (or <c>partial</c> when only the host part failed) with a fixed note, never the driver's message.
/// </summary>
public sealed class MongoStorageStatisticsSource : IStorageStatisticsSource
{
    /// <summary>Timeout applied to each statistics command when none is passed to the constructor: 5 seconds.</summary>
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(5);

    internal const int BiggestCollections = 5;
    private const int MaxCollectionsInspected = 200;

    private readonly IMongoStatisticsReader _reader;
    private readonly ILogger? _logger;

    /// <summary>Creates the source over a live database, reading through a <c>MongoStatisticsReader</c>.</summary>
    /// <param name="database">The database whose tenant figures and host statistics are read.</param>
    /// <param name="commandTimeout">Timeout of each command group (tenant part, host part); <see cref="DefaultCommandTimeout"/> when <see langword="null"/>.</param>
    /// <param name="logger">Receives a warning when a part cannot be read; no logging when <see langword="null"/>.</param>
    public MongoStorageStatisticsSource(IMongoDatabase database, TimeSpan? commandTimeout = null, ILogger<MongoStorageStatisticsSource>? logger = null)
        : this(new MongoStatisticsReader(database, commandTimeout ?? DefaultCommandTimeout), commandTimeout ?? DefaultCommandTimeout, logger)
    {
    }

    internal MongoStorageStatisticsSource(IMongoStatisticsReader reader, TimeSpan commandTimeout, ILogger? logger = null)
    {
        _reader = reader;
        CommandTimeout = commandTimeout;
        _logger = logger;
    }

    internal TimeSpan CommandTimeout { get; }

    /// <inheritdoc/>
    /// <remarks>Always <c>mongodb</c>.</remarks>
    public string Key => "mongodb";

    /// <inheritdoc/>
    /// <remarks>Always <c>MongoDB</c>.</remarks>
    public string DisplayName => "MongoDB";

    /// <inheritdoc/>
    /// <remarks>Reads the tenant figures (when <c>IncludeTenant</c> is set) and the host figures (when <c>IncludeHost</c> is set), each under the command timeout. A failure of the tenant part returns an unavailable card; a failure of only the host part returns a partial card (amber) with a fixed note. The driver's message is logged, never returned. Cancellation by the caller is not treated as a failure.</remarks>
    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        IReadOnlyList<TenantDatasetFigures> datasets = [];
        try
        {
            if (context.IncludeTenant)
            {
                datasets = await WithTimeoutAsync(token => ReadTenantAsync(context, token), cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(exception, clock.ElapsedMilliseconds);
        }

        var totals = StorageTenantActivity.Metrics(datasets).ToList();
        var tables = context.IncludeTenant
            ? StorageTenantActivity.Tables(datasets, DateOnly.FromDateTime(context.Now.UtcDateTime)).ToList()
            : [];
        var state = StorageSourceState.Ok;
        var severity = StatusSeverity.Ok;
        string? note = null;
        if (context.IncludeHost)
        {
            try
            {
                var (hostTotals, hostTable) = await WithTimeoutAsync(token => ReadHostAsync(token), cancellationToken);
                totals.AddRange(hostTotals);
                tables.Add(hostTable);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(exception, "The MongoDB host statistics could not be read.");
                state = StorageSourceState.Partial;
                severity = StatusSeverity.Amber;
                note = StorageTenantActivity.HostPartFailedNote;
            }
        }

        return new StorageSourceStatistics(Key, DisplayName, state, severity, totals, null, tables, note, clock.ElapsedMilliseconds);
    }

    private async Task<IReadOnlyList<TenantDatasetFigures>> ReadTenantAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var untilExclusive = new DateTimeOffset(context.Now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var since = new DateTimeOffset(StorageTenantActivity.WindowStart(DateOnly.FromDateTime(context.Now.UtcDateTime)).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var figures = new List<TenantDatasetFigures>(3);
        foreach (var key in new[] { StorageTenantActivity.LedgerKey, StorageTenantActivity.RunsKey, StorageTenantActivity.SessionsKey })
        {
            figures.Add(await _reader.DatasetAsync(key, context.TenantId, since, untilExclusive, cancellationToken));
        }

        return figures;
    }

    private async Task<(IReadOnlyList<StorageMetric> Totals, StorageTable Table)> ReadHostAsync(CancellationToken cancellationToken)
    {
        var stats = await _reader.DbStatsAsync(cancellationToken);
        var names = await _reader.CollectionNamesAsync(cancellationToken);
        var collections = new List<(string Name, BsonDocument Stats)>();
        foreach (var name in names.Where(name => !name.StartsWith("system.", StringComparison.Ordinal)).Take(MaxCollectionsInspected))
        {
            // A view or a collection that vanished between the listing and the command is skipped, not an error.
            BsonDocument? collection;
            try
            {
                collection = await _reader.CollStatsAsync(name, cancellationToken);
            }
            catch (MongoCommandException)
            {
                continue;
            }

            if (collection is not null)
            {
                collections.Add((name, collection));
            }
        }

        return (MapDbStats(stats), MapCollections(collections, names.Count > MaxCollectionsInspected));
    }

    private async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CommandTimeout);
        return await work(cts.Token).WaitAsync(CommandTimeout, cancellationToken);
    }

    private StorageSourceStatistics Failed(Exception exception, long durationMs)
    {
        var timedOut = exception is TimeoutException or OperationCanceledException;
        _logger?.LogWarning(exception, "The MongoDB statistics could not be read.");
        return StorageSourceStatistics.Without(
            Key, DisplayName, StorageSourceState.Unavailable,
            timedOut ? StorageTenantActivity.TimedOutNote : StorageTenantActivity.CouldNotReadNote,
            StatusSeverity.Red, durationMs);
    }

    /// <summary>The <c>dbStats</c> reply as host metrics (sizes in bytes). A field the server does not return is left out.</summary>
    internal static IReadOnlyList<StorageMetric> MapDbStats(BsonDocument stats)
    {
        var metrics = new List<StorageMetric>(5);
        Add(metrics, stats, "dataSize", "Data size", StorageUnit.Bytes);
        Add(metrics, stats, "storageSize", "Storage size", StorageUnit.Bytes);
        Add(metrics, stats, "indexSize", "Index size", StorageUnit.Bytes);
        Add(metrics, stats, "objects", "Documents", StorageUnit.Count);
        Add(metrics, stats, "collections", "Collections", StorageUnit.Count);
        return metrics;

        static void Add(List<StorageMetric> list, BsonDocument document, string field, string label, string unit)
        {
            if (document.TryGetValue(field, out var value) && value.IsNumeric)
            {
                list.Add(new StorageMetric(field, label, value.ToDouble(), unit, StatusScope.Host));
            }
        }
    }

    /// <summary>
    /// The biggest collections (by storage size, then name; at most <see cref="BiggestCollections"/>) from the <c>$collStats</c>
    /// <c>storageStats</c> sub-documents, as a host table.
    /// </summary>
    internal static StorageTable MapCollections(IEnumerable<(string Name, BsonDocument Stats)> collections, bool truncated = false)
    {
        var rows = collections
            .Select(entry =>
            {
                var storage = entry.Stats.TryGetValue("storageStats", out var value) && value.IsBsonDocument ? value.AsBsonDocument : new BsonDocument();
                return new
                {
                    entry.Name,
                    Count = Number(storage, "count"),
                    Size = Number(storage, "size"),
                    StorageSize = Number(storage, "storageSize"),
                    IndexSize = Number(storage, "totalIndexSize")
                };
            })
            .OrderByDescending(row => row.StorageSize)
            .ThenBy(row => row.Name, StringComparer.Ordinal)
            .Take(BiggestCollections)
            .Select(row => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["collection"] = row.Name,
                ["documents"] = row.Count,
                ["size"] = row.Size,
                ["storageSize"] = row.StorageSize,
                ["indexSize"] = row.IndexSize
            })
            .ToArray();

        return new StorageTable(
            "biggestCollections", $"Biggest collections (top {BiggestCollections})",
            [
                new StorageColumn("collection", "Collection", null),
                new StorageColumn("documents", "Documents", StorageUnit.Count),
                new StorageColumn("size", "Data size", StorageUnit.Bytes),
                new StorageColumn("storageSize", "Storage size", StorageUnit.Bytes),
                new StorageColumn("indexSize", "Index size", StorageUnit.Bytes)
            ],
            rows, truncated, StatusScope.Host);
    }

    private static long Number(BsonDocument document, string field)
        => document.TryGetValue(field, out var value) && value.IsNumeric ? value.ToInt64() : 0;
}
