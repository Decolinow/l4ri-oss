namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Optional capability of a generation client whose server has a job queue: a read-only look at it, for an operator panel.
/// </summary>
public interface IGenerationQueueStatus
{
    /// <summary>
    /// Asks the server for its queue. It never queues work and never costs anything. A server that does not answer is reported in
    /// the result (<see cref="GenerationQueueHealth.Reachable"/> false) instead of thrown; only cancellation throws.
    /// </summary>
    Task<GenerationQueueHealth> GetQueueHealthAsync(CancellationToken cancellationToken = default);
}

/// <summary>What the queue of a generation server looked like when it was asked.</summary>
/// <param name="Reachable">Whether the server answered.</param>
/// <param name="Running">Jobs being run (0 when unreachable).</param>
/// <param name="Pending">Jobs waiting (0 when unreachable).</param>
/// <param name="MaxDepth">The number of running plus pending jobs at which this client refuses a new one.</param>
/// <param name="Error">Why the server did not answer, as a short category name with no address, token or response text; null when reachable.</param>
public sealed record GenerationQueueHealth(bool Reachable, int Running, int Pending, int MaxDepth, string? Error = null)
{
    /// <summary>True when the server answered and the queue is below <see cref="MaxDepth"/>.</summary>
    public bool AcceptsJobs => Reachable && Running + Pending < MaxDepth;
}
