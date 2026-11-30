namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The one rule of run fencing, so that every store applies it the same way.
/// </summary>
/// <remarks>
/// A worker that holds a run's lease gets a fencing token (epoch) from <c>IDistributedLockHandle.FencingToken</c>: it
/// grows with every acquisition of that lease. The worker sends the token with the writes it makes (event publication,
/// checkpoint writes, the heartbeat and the terminal transition), and a store keeps the highest token it has accepted for
/// the run. A write whose token is lower than the stored one comes from a worker whose lease was taken over, and the
/// store refuses it without changing anything. Token <see cref="Unfenced"/> (0) means "no fencing": such a write is
/// never refused and never changes the stored token, which keeps stores and callers written before fencing working.
/// </remarks>
public static class RunFencing
{
    /// <summary>The token of a writer that is not fenced (no lease epoch available).</summary>
    public const long Unfenced = 0;

    /// <summary>
    /// True when a write carrying <paramref name="writerToken"/> must be refused by a store that has accepted
    /// <paramref name="storedToken"/>: the writer is fenced (not <see cref="Unfenced"/>) and its token is lower.
    /// An equal token is the same worker again and is accepted.
    /// </summary>
    public static bool IsStale(long storedToken, long writerToken)
        => writerToken != Unfenced && writerToken < storedToken;

    /// <summary>The token a store keeps after accepting a write: the higher of the two.</summary>
    public static long Advance(long storedToken, long writerToken) => Math.Max(storedToken, writerToken);
}
