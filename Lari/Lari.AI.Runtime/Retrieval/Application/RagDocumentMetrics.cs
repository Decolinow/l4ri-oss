using System.Diagnostics.Metrics;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Observability.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// The gauge <c>rag.documents{status, warning}</c>: documents of the installation by catalog status (processing, ready,
/// failed) and by warning (none, graph_incomplete). The count comes from the catalog and is cached for 60 seconds, so the load on
/// the catalog does not depend on the scrape interval; every replica reports the same shared figure, and the panels take the max.
/// Reports nothing until the first count succeeded. No tenant, collection or document is ever a label.
/// </summary>
public sealed class RagDocumentMetrics : IHostedService, IDisposable
{
    internal static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(60);

    private readonly CachedPoll<IReadOnlyList<RagDocumentCount>> _counts;
    private readonly Meter? _ownedMeter;

    /// <summary>Creates the metrics; the clock and meter are optional.</summary>
    public RagDocumentMetrics(IServiceScopeFactory scopes, TimeProvider? clock = null, Meter? meter = null)
        : this(
            async cancellationToken =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var catalog = scope.ServiceProvider.GetService<IRagCatalogStore>();
                if (catalog is null)
                {
                    return Array.Empty<RagDocumentCount>();
                }

                return await catalog.CountDocumentsAsync(cancellationToken);
            },
            clock ?? TimeProvider.System,
            meter)
    {
    }

    internal RagDocumentMetrics(Func<CancellationToken, ValueTask<IReadOnlyList<RagDocumentCount>>> read, TimeProvider clock, Meter? meter = null)
    {
        _counts = new CachedPoll<IReadOnlyList<RagDocumentCount>>(async cancellationToken => await read(cancellationToken), clock, CacheTime);
        var target = meter ?? (_ownedMeter = new Meter(LariDiagnostics.ServiceName));
        target.CreateObservableGauge(
            "rag.documents",
            Observe,
            unit: "{document}",
            description: "Documents of the installation by catalog status (processing, ready, failed) and warning (none, graph_incomplete); counted from the catalog and cached for 60 s");
    }

    /// <summary>Reads the catalog now (tests).</summary>
    internal Task RefreshAsync() => _counts.RefreshAsync();

    private IEnumerable<Measurement<long>> Observe()
    {
        if (!_counts.TryGet(out var counts))
        {
            return [];
        }

        List<Measurement<long>> measurements = [];
        foreach (var status in new[] { RagDocumentStatus.Processing, RagDocumentStatus.Ready, RagDocumentStatus.Failed })
        {
            foreach (var incomplete in new[] { false, true })
            {
                var total = counts.Where(row => row.Status == status && row.GraphIncomplete == incomplete).Sum(row => row.Count);
                measurements.Add(new Measurement<long>(
                    total,
                    new KeyValuePair<string, object?>("status", status.ToString().ToLowerInvariant()),
                    new KeyValuePair<string, object?>("warning", incomplete ? "graph_incomplete" : "none")));
            }
        }

        return measurements;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose() => _ownedMeter?.Dispose();
}
