namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// An erasure of memories that did not reach every tier (full text, vector, the queued vector writes, the memory graph). The memory
/// stays listed as live, so the erasure can be retried; a retry is idempotent. The message names the tiers and never the content.
/// </summary>
public sealed class MemoryEraseIncompleteException : InvalidOperationException
{
    /// <param name="failedTiers">The tiers that did not confirm, for example <c>fulltext</c>, <c>vector</c>, <c>vector-jobs</c>, <c>memory-graph</c>.</param>
    /// <param name="failedMemories">The number of memories that stay live; 1 for the erasure of a single memory.</param>
    /// <param name="innerException">The first tier failure, for the logs.</param>
    public MemoryEraseIncompleteException(IReadOnlyCollection<string> failedTiers, int failedMemories = 1, Exception? innerException = null)
        : base(BuildMessage(failedTiers, failedMemories), innerException)
    {
        FailedTiers = failedTiers;
        FailedMemories = failedMemories;
    }

    /// <summary>The tiers that did not confirm the erasure.</summary>
    public IReadOnlyCollection<string> FailedTiers { get; }

    /// <summary>The number of memories that stay live.</summary>
    public int FailedMemories { get; }

    private static string BuildMessage(IReadOnlyCollection<string> failedTiers, int failedMemories)
        => $"Memory deletion did not complete on every backend: {string.Join(", ", failedTiers)} did not confirm"
            + (failedMemories > 1 ? $" for {failedMemories} memories" : string.Empty)
            + ". The memory stays listed as live until every tier confirms; retry the deletion.";
}
