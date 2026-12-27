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
    /// Appends the events in as few round trips as the store allows. Like <see cref="AppendAsync"/> it is idempotent by
    /// <see cref="AgentRunEvent.EventId"/>: an event that is already stored is replaced (or skipped), so a feed that delivers a batch again
    /// does not duplicate it, and an id that appears twice in the batch stores the later one. An empty list does nothing.
    /// </summary>
    /// <remarks>A default member that appends one by one, so a third-party store compiles; the shipped stores override it with one write.</remarks>
    async ValueTask AppendBatchAsync(IReadOnlyList<AgentRunEvent> runEvents, CancellationToken cancellationToken = default)
    {
        foreach (var runEvent in runEvents)
        {
            await AppendAsync(runEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The highest <see cref="AgentRunEvent.Sequence"/> among the events whose <see cref="AgentRunEvent.RunId"/> is
    /// <paramref name="runId"/> (the numbers of that run's own event stream), or 0 when the run has none. A run that was paused for
    /// a long time seeds its counter from here as well as from the bus: the bus forgets a run (the in-memory bus after its retention,
    /// the Redis bus when the run stream expires), and a resume that seeded from the bus alone would renumber from 1 over the stored
    /// history. The history can lag the bus by the observer's delay, so callers take the larger of the two.
    /// </summary>
    /// <remarks>A default interface member over <see cref="GetByRunAsync(AgentRunId, long, CancellationToken)"/> so a third-party store compiles; the durable stores override it with an indexed query.</remarks>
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
    /// Like <see cref="GetByRunAsync(AgentRunId, long, CancellationToken)"/>, for the events of <paramref name="tenantId"/> only: a run of another
    /// tenant returns nothing, as do events without a tenant and an empty <paramref name="tenantId"/>. A caller that holds a tenant should use this one. The default filters the unscoped read; the shipped
    /// database stores filter in the query.
    /// </summary>
    async ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        string tenantId,
        AgentRunId rootRunId,
        long afterSequence,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(tenantId)) return [];
        var all = await GetByRunAsync(rootRunId, afterSequence, cancellationToken).ConfigureAwait(false);
        return all.Where(e => string.Equals(e.TenantId, tenantId, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>
    /// Every event for every run ever started in <paramref name="sessionId"/>,
    /// ordered by <see cref="AgentRunEvent.Timestamp"/> then
    /// <see cref="AgentRunEvent.Sequence"/>. Powers full-session history
    /// reload in one query instead of one round-trip per message. Bounded by
    /// <paramref name="limit"/> (defaulting to a value safe for a single
    /// admin-facing read, matching this codebase's other bounded aggregate
    /// reads); callers that hit the cap fall back to
    /// <see cref="GetByRunAsync(AgentRunId, long, CancellationToken)"/> per run for anything not included.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string sessionId,
        int limit = 5_000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The newest <paramref name="limit"/> events of <paramref name="sessionId"/>, in the same order as <see cref="GetBySessionAsync(string, int, CancellationToken)"/>
    /// (oldest of them first): the tail of a long conversation, which is what a reloaded screen shows. The default reads
    /// <see cref="DefaultTailWindow"/> events with <see cref="GetBySessionAsync(string, int, CancellationToken)"/> and keeps the last ones; the shipped stores read only the tail.
    /// </summary>
    async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionNewestAsync(
        string sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var all = await GetBySessionAsync(sessionId, DefaultTailWindow, cancellationToken).ConfigureAwait(false);
        return all.Count <= limit ? all : all.Skip(all.Count - Math.Max(0, limit)).ToArray();
    }

    /// <summary>
    /// Like <see cref="GetBySessionAsync(string, int, CancellationToken)"/>, for the events of <paramref name="tenantId"/> only: a session id of another tenant that
    /// happens to be the same string returns nothing. A caller that holds a tenant should use this one. The default filters the
    /// unscoped read; the shipped stores filter in the query.
    /// </summary>
    async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string tenantId,
        string sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var all = await GetBySessionAsync(sessionId, limit, cancellationToken).ConfigureAwait(false);
        return all.Where(e => string.Equals(e.TenantId, tenantId, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>
    /// Like <see cref="GetBySessionNewestAsync(string, int, CancellationToken)"/>, for the events of <paramref name="tenantId"/> only
    /// (see <see cref="GetBySessionAsync(string, string, int, CancellationToken)"/>).
    /// </summary>
    async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionNewestAsync(
        string tenantId,
        string sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var newest = await GetBySessionNewestAsync(sessionId, limit, cancellationToken).ConfigureAwait(false);
        return newest.Where(e => string.Equals(e.TenantId, tenantId, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>How many events the default <see cref="GetBySessionNewestAsync(string, int, CancellationToken)"/> reads to find the newest ones.</summary>
    public const int DefaultTailWindow = 100_000;

    /// <summary>
    /// Removes every stored event of <paramref name="sessionId"/> in <paramref name="tenantId"/>, including events projected from nested runs.
    /// Used when a conversation is deleted, because the events hold the full answer text and the tool arguments and results.
    /// </summary>
    /// <returns>The number of events removed.</returns>
    /// <remarks>A default member that removes nothing, so a third-party store compiles; the shipped stores override it.</remarks>
    ValueTask<int> DeleteBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>
    /// Deletes the events of the listed runs of the tenant, those of the delegated child runs whose root run is listed included, and returns
    /// how many were removed. First-party stores implement it; the default removes nothing.
    /// </summary>
    ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>
    /// Removes at most <paramref name="batchSize"/> events older than <paramref name="cutoff"/>, for the retention cleanup, which calls it
    /// until it returns less than the batch size.
    /// </summary>
    /// <returns>The number of events removed.</returns>
    /// <remarks>A default member that removes nothing; the shipped stores override it.</remarks>
    ValueTask<int> DeleteOlderThanAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>The same removal as the overload without a tenant, limited to the events of <paramref name="tenantId"/>.</summary>
    /// <returns>The number of events removed.</returns>
    /// <remarks>A default member that removes nothing; the shipped stores override it.</remarks>
    ValueTask<int> DeleteOlderThanAsync(string tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);
}
