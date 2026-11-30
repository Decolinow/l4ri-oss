using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Bridges the existing streaming pipeline (ILariEventSink routed by
/// LariEventStreamingObserver/DefaultEventRouter) to a durable
/// IAgentRunEventStore. It reuses the
/// sink/router plumbing that already existed for Kafka forwarding, rather
/// than a bespoke observation path direct from the runtime.
/// </summary>
public sealed class PersistentAgentRunEventSink : ILariEventSink
{
    /// <summary>The sink name, <c>durable-history</c>, that the catch-all route registered by <c>AddLariPersistentRunEventHistoryStreaming</c> refers to.</summary>
    public const string SinkName = "durable-history";

    private readonly IAgentRunEventStore _store;

    /// <summary>Creates the sink over the durable run-event store.</summary>
    /// <param name="store">The store each event is appended to.</param>
    public PersistentAgentRunEventSink(IAgentRunEventStore store)
    {
        _store = store;
    }

    /// <inheritdoc/>
    /// <remarks>Always <see cref="SinkName"/>.</remarks>
    public string Name => SinkName;

    /// <inheritdoc/>
    /// <remarks>Appends the event to the <see cref="IAgentRunEventStore"/>; a store failure propagates to the router.</remarks>
    public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
        => _store.AppendAsync(@event, ct);
}
