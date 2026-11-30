using System.Diagnostics.Metrics;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Extensions.Web.Status;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

/// <summary><c>lari.store.size_bytes</c> and <c>lari.store.objects</c> read the cached figures and never trigger a collection.</summary>
public sealed class StoreStatisticsMetricsTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private sealed class FakeStore(string key, params (string Metric, double Value, string Unit)[] metrics) : IStorageStatisticsSource
    {
        public string Key => key;

        public string DisplayName => key;

        public int Calls { get; private set; }

        public ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
        {
            Calls++;
            var totals = context.IncludeHost
                ? metrics.Select(static m => new StorageMetric(m.Metric, m.Metric, m.Value, m.Unit, StatusScope.Host)).ToList()
                : [];
            return ValueTask.FromResult(new StorageSourceStatistics(key, key, StorageSourceState.Ok, StatusSeverity.Ok, totals, null, [], null, 1));
        }
    }

    private static List<(string Name, double Value, string Store, string? Kind)> Collect(Meter meter)
    {
        var seen = new List<(string, double, string, string?)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            string store = string.Empty;
            string? kind = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "store") store = tag.Value!.ToString()!;
                else if (tag.Key == "kind") kind = tag.Value!.ToString();
            }

            seen.Add((instrument.Name, value, store, kind));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return seen;
    }

    private static ServiceProvider Host(FakeClock clock, params FakeStore[] stores)
        => StatusTestHost.Build(
            [],
            null,
            clock,
            services =>
            {
                services.RemoveAll<IStorageStatisticsSource>();
                foreach (var store in stores) services.AddSingleton<IStorageStatisticsSource>(store);
            });

    [Fact]
    public async Task BeforeTheStorageViewWasCollected_NothingIsReportedAndNothingIsCollected()
    {
        var mongo = new FakeStore("mongodb", ("storageSize", 1000, StorageUnit.Bytes));
        await using var provider = Host(new FakeClock(Start), mongo);
        using var meter = new Meter("store-stats-test-" + Guid.NewGuid());
        using var metrics = new StoreStatisticsMetrics(provider.GetRequiredService<StorageStatusService>(), meter);

        Assert.Empty(Collect(meter));
        Assert.Equal(0, mongo.Calls);
    }

    [Fact]
    public async Task AfterAHostCollection_TheCachedFiguresAreReportedWithFixedLabels_AndAScrapeDoesNotCollectAgain()
    {
        var mongo = new FakeStore("mongodb", ("storageSize", 5_000_000, StorageUnit.Bytes), ("objects", 1234, StorageUnit.Count), ("dataSize", 1, StorageUnit.Bytes));
        var postgres = new FakeStore("postgresql", ("databaseSize", 7_000_000, StorageUnit.Bytes), ("tables", 40, StorageUnit.Count));
        var qdrant = new FakeStore("qdrant", ("points", 900, StorageUnit.Count), ("collections", 2, StorageUnit.Count));
        var neo4j = new FakeStore("neo4j", ("nodes", 50, StorageUnit.Count), ("allRelationships", 70, StorageUnit.Count));
        var unmapped = new FakeStore("redis", ("keys", 9, StorageUnit.Count));
        await using var provider = Host(new FakeClock(Start), mongo, postgres, qdrant, neo4j, unmapped);
        var storage = provider.GetRequiredService<StorageStatusService>();
        await storage.GetAsync("tenant-a", includeHost: true, TestContext.Current.CancellationToken);
        var callsAfterCollection = mongo.Calls;
        using var meter = new Meter("store-stats-test-" + Guid.NewGuid());
        using var metrics = new StoreStatisticsMetrics(storage, meter);

        var first = Collect(meter);
        var second = Collect(meter);

        Assert.Equal(first.Order().ToArray(), second.Order().ToArray());
        Assert.Equal(callsAfterCollection, mongo.Calls);
        Assert.Contains(("lari.store.size_bytes", 5_000_000d, "mongodb", (string?)null), first);
        Assert.Contains(("lari.store.size_bytes", 7_000_000d, "postgresql", (string?)null), first);
        Assert.Contains(("lari.store.objects", 1234d, "mongodb", (string?)"documents"), first);
        Assert.Contains(("lari.store.objects", 900d, "qdrant", (string?)"points"), first);
        Assert.Contains(("lari.store.objects", 50d, "neo4j", (string?)"nodes"), first);
        Assert.Contains(("lari.store.objects", 70d, "neo4j", (string?)"relationships"), first);
        Assert.Equal(6, first.Count);
        string[] stores = ["mongodb", "postgresql", "qdrant", "neo4j"];
        Assert.All(first, entry => Assert.Contains(entry.Store, stores));
    }

    [Fact]
    public async Task FiguresOlderThanTwiceTheCacheTimeAreNotReported()
    {
        var clock = new FakeClock(Start);
        var mongo = new FakeStore("mongodb", ("storageSize", 1000, StorageUnit.Bytes));
        await using var provider = Host(clock, mongo);
        var storage = provider.GetRequiredService<StorageStatusService>();
        await storage.GetAsync("tenant-a", includeHost: true, TestContext.Current.CancellationToken);
        using var meter = new Meter("store-stats-test-" + Guid.NewGuid());
        using var metrics = new StoreStatisticsMetrics(storage, meter);
        Assert.NotEmpty(Collect(meter));

        clock.Advance(TimeSpan.FromHours(2));

        Assert.Empty(Collect(meter));
    }
}
