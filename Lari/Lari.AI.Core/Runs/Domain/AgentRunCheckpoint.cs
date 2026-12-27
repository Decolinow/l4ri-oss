namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The last known position of a run, so it can be resumed or inspected without reading its events.
/// </summary>
/// <param name="RunId">The run.</param>
/// <param name="State">State of the run at the checkpoint.</param>
/// <param name="LastSequence">Sequence number of the last event recorded.</param>
/// <param name="UpdatedAt">When the checkpoint was written.</param>
public sealed record AgentRunCheckpoint(
    AgentRunId RunId,
    AgentRunState State,
    long LastSequence,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Tenant of the run; <c>null</c> on a checkpoint stored before it carried one.</summary>
    public string? TenantId { get; init; }
    /// <summary>Type of the last event; <c>null</c> when there was none.</summary>
    public AgentRunEventType? LastEventType { get; init; }
    /// <summary>Message of the last event; <c>null</c> when there was none.</summary>
    public string? LastMessage { get; init; }

    /// <summary>
    /// The fencing token (lease epoch, see <see cref="RunFencing"/>) of the worker that wrote this checkpoint; on a stored
    /// checkpoint, the highest token the store has accepted. 0 (also the value of every checkpoint stored before fencing
    /// existed) means the writer was not fenced.
    /// </summary>
    public long FencingToken { get; init; }
}
