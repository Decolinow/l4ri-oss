using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The gauges <c>lari.store.size_bytes{store}</c> and <c>lari.store.objects{store, kind}</c>. They read the install-wide figures the
/// Storage view of the administration already collected and cached (<see cref="StorageStatusService.PeekHostSources"/>): a scrape never
/// triggers a collection, so the load on the stores does not depend on the scrape interval, and a store that was never collected (or whose
/// source failed) reports nothing. The label values come from a fixed table: <c>store</c> is one of mongodb, postgresql, qdrant, neo4j and
/// <c>kind</c> one of documents, points, nodes, relationships.
/// </summary>
public sealed class StoreStatisticsMetrics : IHostedService, IDisposable
{
    /// <summary>(source key, metric key) to the series that figure feeds.</summary>
    private static readonly (string Source, string Metric, string Store, string? Kind)[] Map =
    [
        ("mongodb", "storageSize", "mongodb", null),
        ("mongodb", "objects", "mongodb", "documents"),
        ("postgresql", "databaseSize", "postgresql", null),
        ("qdrant", "points", "qdrant", "points"),
        ("neo4j", "nodes", "neo4j", "nodes"),
        ("neo4j", "allRelationships", "neo4j", "relationships"),
    ];

    private readonly StorageStatusService _storage;
    private readonly Meter? _ownedMeter;

    /// <param name="storage">The storage status service whose host store statistics the gauges read.</param>
    /// <param name="meter">Defaults to a meter named like the runtime meter, which the host's OpenTelemetry pipeline already subscribes to.</param>
    public StoreStatisticsMetrics(StorageStatusService storage, Meter? meter = null)
    {
        _storage = storage;
        var target = meter ?? (_ownedMeter = new Meter("Lari.AI.Runtime"));
        target.CreateObservableGauge(
            "lari.store.size_bytes",
            () => Observe(static entry => entry.Kind is null),
            unit: "By",
            description: "Size of each datastore as last collected for the Storage view (reports nothing until it has been collected)");
        target.CreateObservableGauge(
            "lari.store.objects",
            () => Observe(static entry => entry.Kind is not null),
            unit: "{object}",
            description: "Objects in each datastore as last collected for the Storage view, by kind (documents, points, nodes, relationships)");
    }

    private IEnumerable<Measurement<double>> Observe(Func<(string Source, string Metric, string Store, string? Kind), bool> include)
    {
        var sources = _storage.PeekHostSources();
        if (sources is null) return [];

        List<Measurement<double>> measurements = [];
        foreach (var entry in Map.Where(include))
        {
            var source = sources.FirstOrDefault(view => view.Key == entry.Source);
            if (source is not { State: Lari.AI.Core.Status.Domain.StorageSourceState.Ok or Lari.AI.Core.Status.Domain.StorageSourceState.Partial }) continue;
            var metric = source.Totals.FirstOrDefault(total => total.Key == entry.Metric);
            if (metric is null) continue;

            var tags = entry.Kind is null
                ? new[] { new KeyValuePair<string, object?>("store", entry.Store) }
                : [new KeyValuePair<string, object?>("store", entry.Store), new KeyValuePair<string, object?>("kind", entry.Kind)];
            measurements.Add(new Measurement<double>(metric.Value, tags));
        }

        return measurements;
    }

    /// <summary>Does nothing: the gauges are created in the constructor, so they exist before the first scrape.</summary>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Does nothing.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Disposes the meter this instance created; a meter passed to the constructor is left to its owner.</summary>
    public void Dispose() => _ownedMeter?.Dispose();
}
