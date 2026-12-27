using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Defines a sink that can receive agent events for persistent storage or streaming.
/// </summary>
public interface ILariEventSink
{
    /// <summary>The name that routes use to refer to the sink (<see cref="SinkRouteOptions.SinkName"/>); compared with ordinal string equality.</summary>
    string Name { get; }
    /// <summary>Writes one event to the destination of the sink. The router calls it for each event its route accepts, in event order; an exception is logged by the observer and does not stop later events.</summary>
    /// <param name="event">The run event to write.</param>
    /// <param name="ct">Cancellation token, cancelled when the observer stops.</param>
    ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default);
}

/// <summary>
/// A sink that can write several events in one operation. The router hands it the events of a batch that its routes accept, in event
/// order, instead of calling <see cref="ILariEventSink.WriteAsync"/> for each.
/// </summary>
public interface IBatchLariEventSink : ILariEventSink
{
    /// <summary>Writes the events, in order, in one operation. A failure means none of them is considered written: the feed delivers them again, so the destination must tolerate a repeat.</summary>
    /// <param name="events">The run events, at least one.</param>
    /// <param name="ct">Cancellation token, cancelled when the observer stops.</param>
    ValueTask WriteBatchAsync(IReadOnlyList<AgentRunEvent> events, CancellationToken ct = default);
}

/// <summary>
/// Controls which events are sent to which sinks.
/// </summary>
public interface ILariEventRouter
{
    /// <summary>Sends one event to the sinks whose routes accept it.</summary>
    /// <param name="event">The run event to route.</param>
    /// <param name="ct">Cancellation token, cancelled when the observer stops.</param>
    ValueTask RouteEventAsync(AgentRunEvent @event, CancellationToken ct = default);

    /// <summary>
    /// Sends the events of a batch, which arrived together and are in order, to the sinks whose routes accept them. A sink that is an
    /// <see cref="IBatchLariEventSink"/> gets its events in one call. The default sends the events one by one.
    /// </summary>
    /// <param name="events">The run events.</param>
    /// <param name="ct">Cancellation token, cancelled when the observer stops.</param>
    async ValueTask RouteEventsAsync(IReadOnlyList<AgentRunEvent> events, CancellationToken ct = default)
    {
        foreach (var @event in events)
        {
            await RouteEventAsync(@event, ct).ConfigureAwait(false);
        }
    }
}
