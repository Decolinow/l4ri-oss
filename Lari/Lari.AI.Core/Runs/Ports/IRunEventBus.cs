using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>Distributes the events of runs to subscribers as they happen.</summary>
public interface IRunEventBus
{
    /// <summary>Publishes the event to the subscribers of its run.</summary>
    ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes to the events of the run, optionally only those after <paramref name="afterSequence"/>.
    /// </summary>
    /// <remarks>
    /// A bus that keeps a bounded live stream and cut it, or dropped events under pressure, tells the subscriber with an event of type
    /// <see cref="AgentRunEventType.HistoryReloadRequired"/> (its <c>Sequence</c> is the highest sequence that may be missing), so the
    /// subscriber reloads from <see cref="IAgentRunEventStore"/> instead of guessing from a gap in the sequence numbers.
    /// </remarks>
    IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId,
        long? afterSequence = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the highest <see cref="AgentRunEvent.Sequence"/> already published
    /// for <paramref name="runId"/>, or 0 if none has been published yet. Used
    /// to seed a run's sequence counter on resume so replay ordering survives
    /// across a process restart instead of restarting from 1.
    /// </summary>
    ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes <paramref name="runEvent"/> on behalf of the worker that holds the run's lease under
    /// <paramref name="fencingToken"/> (see <see cref="RunFencing"/>). When the bus has already accepted a higher token
    /// for the run, the publication is refused: nothing is published and the result is <c>false</c>. The check and the
    /// publication are one atomic step. Token <see cref="RunFencing.Unfenced"/> (0) publishes like
    /// <see cref="PublishAsync"/> and is never refused.
    /// </summary>
    /// <remarks>
    /// A default interface member: a bus that does not implement fencing publishes unconditionally and returns
    /// <c>true</c>, so adding the member breaks nothing. A decorator around a bus must override it and forward the
    /// token, or the fencing of the inner bus is bypassed.
    /// </remarks>
    async ValueTask<bool> TryPublishAsync(
        AgentRunEvent runEvent,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        await PublishAsync(runEvent, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Records <paramref name="fencingToken"/> as the highest token for <paramref name="runId"/> without publishing
    /// anything, so a worker that has just taken a run over shuts out the previous holder before it reads the last
    /// sequence. <c>false</c> means a higher token is already recorded and the caller does not own the run. Same default
    /// and decorator rules as <see cref="TryPublishAsync"/>; the default returns <c>true</c>.
    /// </summary>
    ValueTask<bool> TryFenceAsync(AgentRunId runId, long fencingToken, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);
}
