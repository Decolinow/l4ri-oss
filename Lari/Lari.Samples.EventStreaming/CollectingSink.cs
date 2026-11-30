using Lari.AI.Core.Runs.Domain;
using Lari.AI.Data.Streaming;

namespace Lari.Samples.EventStreaming;

/// <summary>
/// A custom <see cref="ILariEventSink"/> named <c>console</c>: it remembers each event it receives (tenant, run, sequence
/// and type) so the sample can print them after the run, in the order the router delivered them. A host that wants a real
/// destination implements the same interface (one method) and registers the sink and a route.
/// </summary>
public sealed class CollectingSink : ILariEventSink
{
    /// <summary>The route name: <c>console</c>.</summary>
    public const string SinkName = "console";

    private readonly object _gate = new();
    private readonly List<AgentRunEvent> _events = new();

    /// <inheritdoc />
    public string Name => SinkName;

    /// <summary>The events received so far, in delivery order.</summary>
    public IReadOnlyList<AgentRunEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return _events.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _events.Add(@event);
        }

        return ValueTask.CompletedTask;
    }
}
