using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Hands out the sequence numbers of a run's events. A run is numbered by the process that executes it; a process that is not the
/// owner (a replica that publishes the end of a background action or the approval decision) must draw from the same numbers, or two
/// events of one run would share a sequence and a client that reconnects with an after-sequence cursor would skip one. A shared
/// implementation (Redis) is atomic across processes; the default one counts in process.
/// </summary>
public interface IRunEventSequenceAllocator
{
    /// <summary>
    /// Returns a sequence strictly above every number this allocator handed out for the run and above <paramref name="atLeast"/>
    /// (the highest number the caller knows of: its own counter, the bus, the event history). Atomic across processes when the
    /// implementation is shared.
    /// </summary>
    ValueTask<long> NextAsync(AgentRunId runId, long atLeast, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the allocator is shared by several processes. A run that cannot have a foreign publisher keeps its local counter and
    /// never pays the round trip, so the runtime asks before it uses one.
    /// </summary>
    bool IsShared => true;
}
