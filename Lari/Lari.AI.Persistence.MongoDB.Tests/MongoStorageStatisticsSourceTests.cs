using Lari.AI.Core.Status.Domain;
using Lari.AI.Persistence.MongoDB.Statistics;
using MongoDB.Bson;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>The mapping of the MongoDB commands to the card and the failure handling, with the commands behind a fake (no server).</summary>
public sealed class MongoStorageStatisticsSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static StorageStatisticsContext Context(bool host) => new("default", host, Now, new StatusThresholds());

    private sealed class FakeReader : IMongoStatisticsReader
    {
        public BsonDocument Stats { get; set; } = new() { { "dataSize", 1000.0 }, { "storageSize", 4096L }, { "indexSize", 512 }, { "objects", 40L }, { "collections", 7 } };

        public Dictionary<string, BsonDocument?> Collections { get; } = new();

        public Func<CancellationToken, Task>? Delay { get; set; }

        public bool FailStats { get; set; }

        public int DatasetCalls { get; private set; }

        public Task<BsonDocument> DbStatsAsync(CancellationToken cancellationToken)
            => FailStats ? throw new InvalidOperationException("mongodb://user:secret@host failed") : Task.FromResult(Stats);

        public Task<IReadOnlyList<string>> CollectionNamesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(Collections.Keys.ToArray());

        public Task<BsonDocument?> CollStatsAsync(string collection, CancellationToken cancellationToken)
            => Task.FromResult(Collections[collection]);

        public async Task<TenantDatasetFigures> DatasetAsync(string key, string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken)
        {
            DatasetCalls++;
            if (Delay is not null)
            {
                await Delay(cancellationToken);
            }

            var today = DateOnly.FromDateTime(Now.UtcDateTime);
            return new TenantDatasetFigures(
                key, StorageTenantActivity.LabelOf(key), 10, Now.AddDays(-30),
                new Dictionary<DateOnly, long> { [today] = 3, [today.AddDays(-2)] = 7 });
        }
    }

    private static BsonDocument CollStats(long count, long size, long storage, long index)
        => new("storageStats", new BsonDocument { { "count", count }, { "size", size }, { "storageSize", storage }, { "totalIndexSize", index } });

    [Fact]
    public void CollectionStatsMapToTheBiggestFiveSortedByStorageSize()
    {
        var collections = Enumerable.Range(1, 8)
            .Select(i => ($"c{i}", CollStats(i, i * 10, i * 100, i)))
            .ToList();

        var table = MongoStorageStatisticsSource.MapCollections(collections);

        Assert.Equal(StatusScope.Host, table.Scope);
        Assert.Equal(5, table.Rows.Count);
        Assert.Equal(["c8", "c7", "c6", "c5", "c4"], table.Rows.Select(row => (string)row["collection"]!));
        Assert.Equal(800L, table.Rows[0]["storageSize"]);
        Assert.Equal(80L, table.Rows[0]["size"]);
        Assert.Equal(8L, table.Rows[0]["documents"]);
        Assert.Equal(8L, table.Rows[0]["indexSize"]);
        Assert.Equal(["collection", "documents", "size", "storageSize", "indexSize"], table.Columns.Select(column => column.Key));
    }

    [Fact]
    public void ACollectionWithoutStorageStatsCountsAsEmptyNotAnError()
    {
        var table = MongoStorageStatisticsSource.MapCollections([("empty", new BsonDocument())]);

        Assert.Equal(0L, table.Rows.Single()["storageSize"]);
    }

    [Fact]
    public void DbStatsMapToByteAndCountMetricsOfTheHostScope()
    {
        var metrics = MongoStorageStatisticsSource.MapDbStats(new BsonDocument { { "dataSize", 1000.0 }, { "storageSize", 4096L }, { "indexSize", 512 }, { "objects", 40L }, { "collections", 7 }, { "ok", 1.0 } });

        Assert.Equal(["dataSize", "storageSize", "indexSize", "objects", "collections"], metrics.Select(metric => metric.Key));
        Assert.All(metrics, metric => Assert.Equal(StatusScope.Host, metric.Scope));
        Assert.Equal(1000d, metrics.Single(metric => metric.Key == "dataSize").Value);
        Assert.Equal(StorageUnit.Bytes, metrics.Single(metric => metric.Key == "dataSize").Unit);
        Assert.Equal(StorageUnit.Count, metrics.Single(metric => metric.Key == "objects").Unit);
    }

    [Fact]
    public async Task TheTenantPartHasTheDatasetsAndNoHostFigure()
    {
        var reader = new FakeReader();
        var source = new MongoStorageStatisticsSource(reader, TimeSpan.FromSeconds(5));

        var card = await source.CollectAsync(Context(host: false), TestContext.Current.CancellationToken);

        Assert.Equal(StorageSourceState.Ok, card.State);
        Assert.Equal(["ledgerRows", "runsRows", "sessionsRows"], card.Totals.Select(metric => metric.Key));
        Assert.All(card.Totals, metric => Assert.Equal(StatusScope.Tenant, metric.Scope));
        Assert.All(card.Tables, table => Assert.Equal(StatusScope.Tenant, table.Scope));
        Assert.Null(card.Limit);
    }

    [Fact]
    public async Task TheGrowthTableHasFourteenDaysAndTheRowsOfEachDay()
    {
        var source = new MongoStorageStatisticsSource(new FakeReader(), TimeSpan.FromSeconds(5));

        var card = await source.CollectAsync(Context(host: false), TestContext.Current.CancellationToken);

        var growth = card.Tables.Single(table => table.Key == "growthPerDay");
        Assert.Equal(14, growth.Rows.Count);
        Assert.Equal("2026-11-13", growth.Rows[0]["day"]);
        Assert.Equal("2026-11-26", growth.Rows[^1]["day"]);
        Assert.Equal(3L, growth.Rows[^1]["ledger"]);
        Assert.Equal(7L, growth.Rows[^3]["ledger"]);
        Assert.Equal(0L, growth.Rows[^2]["ledger"]);
    }

    [Fact]
    public async Task TheHostPartAddsTheDatabaseSizesAndTheBiggestCollections()
    {
        var reader = new FakeReader();
        reader.Collections["agent_runs"] = CollStats(5, 50, 500, 5);
        reader.Collections["system.views"] = CollStats(1, 1, 1, 1);
        var source = new MongoStorageStatisticsSource(reader, TimeSpan.FromSeconds(5));

        var card = await source.CollectAsync(Context(host: true), TestContext.Current.CancellationToken);

        Assert.Equal(1000d, card.Totals.Single(metric => metric.Key == "dataSize").Value);
        var biggest = card.Tables.Single(table => table.Key == "biggestCollections");
        Assert.Equal(["agent_runs"], biggest.Rows.Select(row => (string)row["collection"]!));
    }

    [Fact]
    public async Task AFailingHostCommandLeavesTheTenantPartAndSaysPartialWithoutTheDriverMessage()
    {
        var source = new MongoStorageStatisticsSource(new FakeReader { FailStats = true }, TimeSpan.FromSeconds(5));

        var card = await source.CollectAsync(Context(host: true), TestContext.Current.CancellationToken);

        Assert.Equal(StorageSourceState.Partial, card.State);
        Assert.Equal(3, card.Totals.Count);
        Assert.DoesNotContain("secret", card.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommandOverTheTimeoutBecomesUnavailable()
    {
        var reader = new FakeReader { Delay = _ => Task.Delay(TimeSpan.FromSeconds(30)) };
        var source = new MongoStorageStatisticsSource(reader, TimeSpan.FromMilliseconds(50));

        var card = await source.CollectAsync(Context(host: true), TestContext.Current.CancellationToken);

        Assert.Equal(StorageSourceState.Unavailable, card.State);
        Assert.Equal(StatusSeverity.Red, card.Severity);
        Assert.Empty(card.Totals);
    }
}
