using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The gauges <c>lari.store.size_bytes{store}</c> and <c>lari.store.objects{store, kind}</c>. They read the install-wide figures the
/// Storage view of the administration collects and caches (<see cref="StorageStatusService.PeekHostSources"/>). The running host collects
/// them itself, 30 seconds after it starts and then every <c>System:Status:StorageCacheSeconds</c>; a scrape never triggers a collection,
/// so the load on the stores does not depend on the scrape interval, and a store that was not collected (or whose source failed) reports
/// nothing. The label values come from a fixed table: <c>store</c> is one of mongodb, postgresql, qdrant, neo4j and
/// <c>kind</c> one of documents, points, nodes, relationships.
/// </summary>
public sealed class StoreStatisticsMetrics : BackgroundService
{
    // Long enough for the host and its stores to be up.
    private static readonly TimeSpan FirstCollectionDelay = TimeSpan.FromSeconds(30);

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
    private readonly ILogger<StoreStatisticsMetrics>? _logger;

    /// <param name="storage">The storage status service whose host store statistics the gauges read.</param>
    /// <param name="meter">Defaults to a meter named like the runtime meter, which the host's OpenTelemetry pipeline already subscribes to.</param>
    /// <param name="logger">Receives a collection that failed; optional.</param>
    public StoreStatisticsMetrics(StorageStatusService storage, Meter? meter = null, ILogger<StoreStatisticsMetrics>? logger = null)
    {
        _storage = storage;
        _logger = logger;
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

    /// <summary>Collects the host figures periodically until the host stops. The gauges themselves exist from the constructor on.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstCollectionDelay, _storage.Clock, stoppingToken).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    await _storage.CollectHostSourcesAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger?.LogWarning(exception, "The store statistics for the metrics could not be collected; the next attempt is in {Period}.", _storage.HostCachePeriod);
                }

                await Task.Delay(_storage.HostCachePeriod, _storage.Clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    /// <summary>Stops the collection and disposes the meter this instance created; a meter passed to the constructor is left to its owner.</summary>
    public override void Dispose()
    {
        base.Dispose();
        _ownedMeter?.Dispose();
    }
}
