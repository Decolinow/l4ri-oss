using System.Diagnostics.Metrics;
using System.Net;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Events;
using MongoDB.Driver.Core.Servers;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.DependencyInjection;

/// <summary>
/// The MongoDB command events become <c>lari.store.duration</c> and <c>lari.store.errors</c> with the fixed vocabularies. A fake event
/// stream stands in for the driver. The meter is process-wide, so the tests of this class run one at a time and filter by the request ids they use.
/// </summary>
[Collection("MongoCommandMetrics")]
public sealed class MongoCommandMetricsTests
{
    private static readonly ConnectionId Connection = new(new ServerId(new ClusterId(1), new DnsEndPoint("localhost", 27017)), 1);
    private static readonly DatabaseNamespace Database = new("lari");

    private sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, string> Tags);

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        public List<Measurement> Measurements { get; } = [];

        public Recorder()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == StoreMetrics.MeterName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
            _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
            _listener.Start();
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? string.Empty);
            lock (Measurements) Measurements.Add(new Measurement(instrument.Name, value, map));
        }

        public void Dispose() => _listener.Dispose();
    }

    private static CommandStartedEvent Started(string command, BsonDocument body, int requestId)
        => new(command, body, Database, operationId: 1, requestId, Connection);

    private static CommandSucceededEvent Succeeded(string command, int requestId, TimeSpan duration)
        => new(command, new BsonDocument("ok", 1), Database, operationId: 1, requestId, Connection, duration);

    private static CommandFailedEvent Failed(string command, int requestId, TimeSpan duration)
        => new(command, Database, new InvalidOperationException("boom"), operationId: 1, requestId, Connection, duration);

    [Fact]
    public void ASuccessfulFind_RecordsTheDurationWithTheCommandAndTheCollectionGroup_AndNoError()
    {
        using var recorder = new Recorder();
        var subscriber = new MongoCommandMetricsSubscriber();

        subscriber.OnStarted(Started("find", new BsonDocument { { "find", "background_actions" }, { "filter", new BsonDocument("tenantId", "tenant-secret") } }, 9001));
        subscriber.OnSucceeded(Succeeded("find", 9001, TimeSpan.FromMilliseconds(40)));

        var duration = Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.duration");
        Assert.Equal(0.04, duration.Value, precision: 6);
        Assert.Equal(["collection_group", "command", "store"], duration.Tags.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("mongodb", duration.Tags["store"]);
        Assert.Equal("find", duration.Tags["command"]);
        Assert.Equal("runs", duration.Tags["collection_group"]);
        Assert.DoesNotContain(recorder.Measurements, m => m.Instrument == "lari.store.errors");
        Assert.Equal(0, subscriber.InFlight);
    }

    [Fact]
    public void AFailedCommand_RecordsTheDurationAndCountsTheErrorWithTheSameLabels()
    {
        using var recorder = new Recorder();
        var subscriber = new MongoCommandMetricsSubscriber();

        subscriber.OnStarted(Started("insert", new BsonDocument { { "insert", "chat_messages" }, { "documents", new BsonArray() } }, 9002));
        subscriber.OnFailed(Failed("insert", 9002, TimeSpan.FromSeconds(1)));

        var error = Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.errors");
        Assert.Equal("insert", error.Tags["command"]);
        Assert.Equal("conversations", error.Tags["collection_group"]);
        Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.duration");
    }

    [Theory]
    [InlineData("acme-private-notes")]
    [InlineData("a_collection_a_module_created")]
    public void ACollectionTheMapDoesNotKnow_IsInTheOtherGroup_NeverItsOwnName(string collection)
    {
        using var recorder = new Recorder();
        var subscriber = new MongoCommandMetricsSubscriber();

        subscriber.OnStarted(Started("aggregate", new BsonDocument { { "aggregate", collection }, { "pipeline", new BsonArray() } }, 9003));
        subscriber.OnSucceeded(Succeeded("aggregate", 9003, TimeSpan.FromMilliseconds(5)));

        var duration = Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.duration");
        Assert.Equal("other", duration.Tags["collection_group"]);
        Assert.DoesNotContain(duration.Tags.Values, v => v.Contains(collection, StringComparison.Ordinal));
    }

    [Fact]
    public void AGetMore_TakesItsGroupFromTheCollectionElement_AndAnUnknownCommandIsOther()
    {
        using var recorder = new Recorder();
        var subscriber = new MongoCommandMetricsSubscriber();

        subscriber.OnStarted(Started("getMore", new BsonDocument { { "getMore", 123456L }, { "collection", "rag_documents" } }, 9004));
        subscriber.OnSucceeded(Succeeded("getMore", 9004, TimeSpan.FromMilliseconds(2)));
        subscriber.OnStarted(Started("createIndexes", new BsonDocument { { "createIndexes", "budgets" } }, 9005));
        subscriber.OnSucceeded(Succeeded("createIndexes", 9005, TimeSpan.FromMilliseconds(2)));

        var durations = recorder.Measurements.Where(m => m.Instrument == "lari.store.duration").ToList();
        Assert.Contains(durations, m => m.Tags["command"] == "getMore" && m.Tags["collection_group"] == "retrieval");
        Assert.Contains(durations, m => m.Tags["command"] == "other" && m.Tags["collection_group"] == "billing");
    }

    [Fact]
    public void AFinishedEventWithoutItsStartedEvent_IsStillCounted_InTheOtherGroup()
    {
        using var recorder = new Recorder();
        var subscriber = new MongoCommandMetricsSubscriber();

        subscriber.OnSucceeded(Succeeded("update", 9006, TimeSpan.FromMilliseconds(3)));

        var duration = Assert.Single(recorder.Measurements, m => m.Instrument == "lari.store.duration");
        Assert.Equal("update", duration.Tags["command"]);
        Assert.Equal("other", duration.Tags["collection_group"]);
    }

    [Fact]
    public void TheInFlightMapIsBounded_WhenFinishedEventsNeverArrive()
    {
        var subscriber = new MongoCommandMetricsSubscriber();

        for (var i = 0; i < MongoCommandMetricsSubscriber.MaxInFlight + 500; i++)
        {
            subscriber.OnStarted(Started("find", new BsonDocument("find", "budgets"), 100_000 + i));
        }

        Assert.Equal(MongoCommandMetricsSubscriber.MaxInFlight, subscriber.InFlight);
    }

    [Fact]
    public void Install_ChainsTheClusterConfiguratorThatWasAlreadySet()
    {
        var settings = new MongoClientSettings();
        var existingRan = false;
        settings.ClusterConfigurator = _ => existingRan = true;

        MongoCommandMetricsSubscriber.Install(settings);
        settings.ClusterConfigurator!.Invoke(new ClusterBuilder());

        Assert.True(existingRan);
    }
}
