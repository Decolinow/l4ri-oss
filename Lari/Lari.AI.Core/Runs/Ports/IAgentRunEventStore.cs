using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Durable, queryable archive of every <see cref="AgentRunEvent"/> ever
/// published, distinct from <see cref="IRunEventBus"/>: the bus is a
/// live/tail transport with bounded retention (see its implementations),
/// this store is the source of truth for anything older than "the last
/// few minutes" - reconnect-after-eviction trace replay
/// and full chat-history reload both read from here, not
/// from the bus.
/// section 3.1.
/// </summary>
public interface IAgentRunEventStore
{
    /// <summary>Appends the event to the run's event log.</summary>
    ValueTask AppendAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default);

    /// <summary>
    /// The highest <see cref="AgentRunEvent.Sequence"/> among the events whose <see cref="AgentRunEvent.RunId"/> is
    /// <paramref name="runId"/> (the numbers of that run's own event stream), or 0 when the run has none. A run that was paused for
    /// a long time seeds its counter from here as well as from the bus: the bus forgets a run (the in-memory bus after its retention,
    /// the Redis bus when the run stream expires), and a resume that seeded from the bus alone would renumber from 1 over the stored
    /// history. The history can lag the bus by the observer's delay, so callers take the larger of the two.
    /// </summary>
    /// <remarks>A default interface member over <see cref="GetByRunAsync"/> so a third-party store compiles; the durable stores override it with an indexed query.</remarks>
    async ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var events = await GetByRunAsync(runId, 0, cancellationToken).ConfigureAwait(false);
        var last = 0L;
        foreach (var runEvent in events)
        {
            if (runEvent.RunId == runId && runEvent.Sequence > last)
            {
                last = runEvent.Sequence;
            }
        }

        return last;
    }

    /// <summary>
    /// Every event correlated to <paramref name="rootRunId"/>: the root run
    /// itself plus every event projected onto it from a nested delegation at
    /// any depth (see <c>AgentRunEvent.SourceRunId</c>), ordered by
    /// <see cref="AgentRunEvent.Sequence"/>. Mirrors
    /// <see cref="IRunEventBus.SubscribeAsync"/>'s <c>afterSequence</c>
    /// contract for symmetry: <c>0</c> (the default) returns full history.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        AgentRunId rootRunId,
        long afterSequence = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Every event for every run ever started in <paramref name="sessionId"/>,
    /// ordered by <see cref="AgentRunEvent.Timestamp"/> then
    /// <see cref="AgentRunEvent.Sequence"/>. Powers full-session history
    /// reload in one query instead of one round-trip per message. Bounded by
    /// <paramref name="limit"/> (defaulting to a value safe for a single
    /// admin-facing read, matching this codebase's other bounded aggregate
    /// reads); callers that hit the cap fall back to
    /// <see cref="GetByRunAsync"/> per run for anything not included.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string sessionId,
        int limit = 5_000,
        CancellationToken cancellationToken = default);
}
