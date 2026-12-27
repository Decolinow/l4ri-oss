using Lari.AI.Core.Runs.Domain;
using Microsoft.Extensions.Options;
using System.Runtime.CompilerServices;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Router that applies the routes of <see cref="StreamingOptions"/>. For each route whose filters accept the event it finds the registered sink with the route's
/// <see cref="SinkRouteOptions.SinkName"/> (the first one with that name; a route whose sink is not registered is skipped without error) and writes to it. The sinks of
/// one event are written concurrently and the call completes when all have finished; if more than one fails, the first exception is rethrown. Two matching routes that name
/// the same sink write the event to it twice.
/// </summary>
public sealed class DefaultEventRouter : ILariEventRouter
{
    private readonly IEnumerable<ILariEventSink> _sinks;
    private readonly IOptions<StreamingOptions> _options;
    // Metadata filters are compiled once per route of the options snapshot, not per event.
    private readonly ConditionalWeakTable<SinkRouteOptions, EventMetadataFilter> _filters = new();

    /// <summary>Creates the router.</summary>
    /// <param name="sinks">The registered sinks, searched by name for each route.</param>
    /// <param name="options">The routes; the metadata filters of a route are compiled once per route object and reused.</param>
    public DefaultEventRouter(IEnumerable<ILariEventSink> sinks, IOptions<StreamingOptions> options)
    {
        _sinks = sinks;
        _options = options;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A route accepts the event when its <see cref="SinkRouteOptions.IncludedEventTypes"/> is empty or contains the name of the event type (case-sensitive), and every one of its
    /// <see cref="SinkRouteOptions.MetadataFilters"/> matches. Events are written to a sink in the order they are routed (the observer routes one event at a time).
    /// </remarks>
    public async ValueTask RouteEventAsync(AgentRunEvent @event, CancellationToken ct = default)
    {
        var routes = _options.Value.Routes;
        var writes = new List<Task>();

        foreach (var route in routes)
        {
            if (ShouldRoute(@event, route))
            {
                var sink = _sinks.FirstOrDefault(s => s.Name == route.SinkName);
                if (sink != null)
                {
                    // Sinks are independent consumers. Preserve event order
                    // per sink (the observer invokes this method serially),
                    // while avoiding one slow analytics/Kafka sink adding a
                    // second sequential round trip to every other sink.
                    writes.Add(sink.WriteAsync(@event, ct).AsTask());
                }
            }
        }

        await Task.WhenAll(writes);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Each sink gets the events that one of its routes accepts, in the order of the batch (an event accepted by two routes of one sink is
    /// written twice, as in <see cref="RouteEventAsync"/>); the sinks are written concurrently. A sink that is an <see cref="IBatchLariEventSink"/>
    /// gets them in one call, any other one is written event by event and stops at the first failure.
    /// </remarks>
    public async ValueTask RouteEventsAsync(IReadOnlyList<AgentRunEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 1)
        {
            await RouteEventAsync(events[0], ct).ConfigureAwait(false);
            return;
        }

        var routes = _options.Value.Routes;
        var bySink = new Dictionary<ILariEventSink, List<AgentRunEvent>>(ReferenceEqualityComparer.Instance);
        foreach (var @event in events)
        {
            foreach (var route in routes)
            {
                if (!ShouldRoute(@event, route))
                {
                    continue;
                }

                var sink = _sinks.FirstOrDefault(s => s.Name == route.SinkName);
                if (sink is null)
                {
                    continue;
                }

                if (!bySink.TryGetValue(sink, out var list))
                {
                    list = [];
                    bySink[sink] = list;
                }

                list.Add(@event);
            }
        }

        await Task.WhenAll(bySink.Select(pair => WriteToSinkAsync(pair.Key, pair.Value, ct))).ConfigureAwait(false);
    }

    private static async Task WriteToSinkAsync(ILariEventSink sink, List<AgentRunEvent> events, CancellationToken ct)
    {
        if (sink is IBatchLariEventSink batchSink)
        {
            await batchSink.WriteBatchAsync(events, ct).ConfigureAwait(false);
            return;
        }

        foreach (var @event in events)
        {
            await sink.WriteAsync(@event, ct).ConfigureAwait(false);
        }
    }

    private bool ShouldRoute(AgentRunEvent @event, SinkRouteOptions route)
    {
        // Filter by event type
        if (route.IncludedEventTypes.Count > 0 && !route.IncludedEventTypes.Contains(@event.Type.ToString()))
        {
            return false;
        }

        // Every metadata filter must match (AND); an empty filter set matches everything.
        return route.MetadataFilters.Count == 0
            || _filters.GetValue(route, EventMetadataFilter.Compile).Matches(@event);
    }
}
