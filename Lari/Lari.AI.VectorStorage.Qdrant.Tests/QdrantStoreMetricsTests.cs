using System.Diagnostics.Metrics;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests;

/// <summary>
/// Qdrant: a call to the store is timed into <c>lari.store.duration</c> and, when it fails, counted in <c>lari.store.errors</c>, with
/// <c>store=qdrant</c>, a command from the fixed list and the constant <c>retrieval</c> group, whatever the (tenant-derived) collection is called.
/// The client points at a port nobody listens on, so every call fails fast and no Qdrant server is needed.
/// </summary>
[Collection("QdrantStoreMetrics")]
public sealed class QdrantStoreMetricsTests
{
    private sealed record Measurement(string Instrument, IReadOnlyDictionary<string, string> Tags);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static QdrantVectorStore UnreachableStore() => new(new QdrantClient("127.0.0.1", 1, https: false));

    [Fact]
    public async Task AFailedSearchAndAFailedUpsert_RecordTheirDurationAndAnError_WithoutTheCollectionName()
    {
        var measurements = new List<Measurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == StoreMetrics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        void Add(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? string.Empty);
            lock (measurements) measurements.Add(new Measurement(instrument.Name, map));
        }

        listener.SetMeasurementEventCallback<double>((i, _, t, _) => Add(i, t));
        listener.SetMeasurementEventCallback<long>((i, _, t, _) => Add(i, t));
        listener.Start();
        var store = UnreachableStore();
        const string tenantCollection = "tenant-acme-private-notes";

        await Assert.ThrowsAnyAsync<Exception>(() => store.SearchAsync(
            tenantCollection, new VectorSearchParams(new float[] { 0.1f, 0.2f }, Limit: 3), Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => store.UpsertAsync(
            tenantCollection, [new VectorRecord("id-1", new float[] { 0.1f, 0.2f }, new Dictionary<string, object>())], Ct));

        var durations = measurements.Where(m => m.Instrument == "lari.store.duration").ToList();
        var errors = measurements.Where(m => m.Instrument == "lari.store.errors").ToList();
        Assert.Equal(["search", "upsert"], durations.Select(m => m.Tags["command"]).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["search", "upsert"], errors.Select(m => m.Tags["command"]).Order(StringComparer.Ordinal).ToArray());
        foreach (var measurement in durations.Concat(errors))
        {
            Assert.Equal(["collection_group", "command", "store"], measurement.Tags.Keys.Order(StringComparer.Ordinal).ToArray());
            Assert.Equal("qdrant", measurement.Tags["store"]);
            Assert.Equal("retrieval", measurement.Tags["collection_group"]);
            Assert.Contains(measurement.Tags["command"], StoreMetricLabels.QdrantCommands);
            Assert.DoesNotContain(measurement.Tags.Values, v => v.Contains("acme", StringComparison.Ordinal));
        }
    }
}
