using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// A subscriber of a run's events did not read them fast enough and the bus stopped holding them for it. Subscribe again with the last
/// sequence received: the history of the run is replayed from there.
/// </summary>
public sealed class RunEventSubscriberFellBehindException : Exception
{
    /// <summary>Creates the exception for the run whose events were not read.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="capacity">How many unread events a subscriber may have.</param>
    public RunEventSubscriberFellBehindException(AgentRunId runId, int capacity)
        : base($"The subscriber of run {runId.Value} fell more than {capacity} events behind; subscribe again from the last sequence received.")
    {
        RunId = runId;
        Capacity = capacity;
    }

    /// <summary>The run whose events were not read in time.</summary>
    public AgentRunId RunId { get; }

    /// <summary>How many unread events a subscriber may have.</summary>
    public int Capacity { get; }
}
