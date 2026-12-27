using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// The global feed of every run's events, split into partitions so replicas can share the work while the events of one run stay in
/// order: a run always lands in the same partition, and a partition has one active reader at a time (the holder of its lease). A bus
/// that has a feed implements this next to <see cref="IRunEventBus"/>; the durable history and the streaming sinks read the feed, not
/// the live tail.
/// </summary>
public interface IRunEventFeed
{
    /// <summary>The number of partitions (at least 1).</summary>
    int PartitionCount { get; }

    /// <summary>
    /// True when other processes read the same feed (the Redis bus): a reader then holds the lease of a partition so only one process
    /// reads it at a time. False for a process-local feed, which only this process reads and which needs no lease (and must not need
    /// Redis to be read).
    /// </summary>
    bool IsShared => true;

    /// <summary>False when the bus was configured not to write the feed: nothing that reads it can start.</summary>
    bool IsAvailable => true;

    /// <summary>
    /// Delivers the events of one partition, in order, to the single caller that holds it. The caller acknowledges each delivery after it
    /// has handled it; a delivery that is not acknowledged is delivered again (to this or another consumer) after the claim idle time.
    /// </summary>
    IAsyncEnumerable<RunEventDelivery> ConsumePartitionAsync(
        int partition,
        string consumer,
        CancellationToken cancellationToken = default);
}

/// <summary>One event of the feed and the way to acknowledge it once it has been handled.</summary>
/// <param name="Event">The event.</param>
/// <param name="AcknowledgeAsync">Marks the delivery as handled; safe to call once.</param>
public sealed record RunEventDelivery(AgentRunEvent Event, Func<ValueTask> AcknowledgeAsync);
