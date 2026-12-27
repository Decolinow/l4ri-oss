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
public sealed class PersistentAgentRunEventSink : IBatchLariEventSink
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

    /// <inheritdoc/>
    /// <remarks>
    /// Joins the answer-text chunks that follow each other in a run (<see cref="MergeTextChunks"/>) and appends what is left with
    /// <see cref="IAgentRunEventStore.AppendBatchAsync"/>, one write for the batch; a store failure propagates to the router.
    /// </remarks>
    public ValueTask WriteBatchAsync(IReadOnlyList<AgentRunEvent> events, CancellationToken ct = default)
        => events.Count == 0 ? ValueTask.CompletedTask : _store.AppendBatchAsync(MergeTextChunks(events), ct);

    /// <summary>
    /// Joins each run of consecutive <see cref="AgentRunEventType.OutputDeltaProduced"/> (or <see cref="AgentRunEventType.ReasoningDeltaProduced"/>)
    /// events of one run and one source into a single event, so a long answer is stored as a few rows instead of one per chunk. Consecutive
    /// means next to each other among the events of that run in the batch; any other event of the run, or a change of run, source or agent,
    /// ends the group. The joined event has the text of the group in <see cref="AgentRunEvent.Message"/> and <see cref="AgentRunEvent.Data"/>,
    /// the time of the first chunk, and the id and sequence of the last one, so the highest sequence of the run is kept and a stored sequence
    /// is never reused. The order of the events of different runs is kept.
    /// </summary>
    /// <param name="events">The events of a batch, in order.</param>
    /// <returns>The events to store.</returns>
    internal static IReadOnlyList<AgentRunEvent> MergeTextChunks(IReadOnlyList<AgentRunEvent> events)
    {
        List<AgentRunEvent>? merged = null;
        // Index in `merged` of the open text group of each run, or absent when the last event of the run was not a text chunk.
        Dictionary<Guid, int>? open = null;
        System.Text.StringBuilder? text = null;
        Dictionary<int, System.Text.StringBuilder>? builders = null;

        for (var i = 0; i < events.Count; i++)
        {
            var current = events[i];
            var runKey = current.RunId.Value;
            if (IsChunk(current))
            {
                if (open is not null && open.TryGetValue(runKey, out var index) && CanJoin(merged![index], current))
                {
                    builders ??= [];
                    if (!builders.TryGetValue(index, out text))
                    {
                        text = new System.Text.StringBuilder(merged[index].Message);
                        builders[index] = text;
                    }

                    text.Append(current.Message);
                    merged[index] = current with { Message = merged[index].Message, Timestamp = merged[index].Timestamp };
                    continue;
                }

                if (merged is null)
                {
                    merged = new List<AgentRunEvent>(events.Count);
                    for (var j = 0; j < i; j++)
                    {
                        merged.Add(events[j]);
                    }
                }

                open ??= [];
                open[runKey] = merged.Count;
                merged.Add(current);
                continue;
            }

            open?.Remove(runKey);
            merged?.Add(current);
        }

        if (merged is null)
        {
            return events;
        }

        if (builders is not null)
        {
            foreach (var (index, joined) in builders)
            {
                var text0 = joined.ToString();
                merged[index] = merged[index] with { Message = text0, Data = text0 };
            }
        }

        return merged;
    }

    private static bool IsChunk(AgentRunEvent runEvent)
        => runEvent.Type is AgentRunEventType.OutputDeltaProduced or AgentRunEventType.ReasoningDeltaProduced
            && runEvent.Data is null or string
            && runEvent.FinishReason is null
            && runEvent.Error is null;

    private static bool CanJoin(AgentRunEvent group, AgentRunEvent next)
        => group.Type == next.Type
            && group.RunId == next.RunId
            && group.SourceRunId == next.SourceRunId
            && group.RootRunId == next.RootRunId
            && group.ParentRunId == next.ParentRunId
            && string.Equals(group.AgentName, next.AgentName, StringComparison.Ordinal)
            && string.Equals(group.TenantId, next.TenantId, StringComparison.Ordinal)
            && string.Equals(group.SessionId, next.SessionId, StringComparison.Ordinal)
            && next.Sequence > group.Sequence;
}
