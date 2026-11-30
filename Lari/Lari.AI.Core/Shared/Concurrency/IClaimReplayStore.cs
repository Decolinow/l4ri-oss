namespace Lari.AI.Core.Shared.Concurrency;

/// <summary>
/// One-time registration of a (scope, nonce) pair so a signed claim that is
/// still valid cannot be presented twice, across processes and restarts when
/// the implementation is shared (Redis). Registration is atomic: of any number
/// of concurrent presentations of the same pair, exactly one gets
/// <c>true</c>.
/// </summary>
public interface IClaimReplayStore
{
    /// <summary>
    /// Registers <paramref name="nonce"/> within <paramref name="scope"/>.
    /// Returns <c>true</c> when the pair was not seen before (the caller may
    /// admit the claim) and <c>false</c> when it was already registered.
    /// </summary>
    /// <param name="scope">What the nonce is unique within, for example the target name.</param>
    /// <param name="nonce">The claim nonce.</param>
    /// <param name="expiresAt">
    /// The instant until which the pair must be remembered. The caller adds any
    /// clock-skew allowance; once passed, the store may forget the pair.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="Exception">
    /// A shared implementation throws when its backing store is unavailable;
    /// callers must treat that as "not registered" and reject the claim.
    /// </exception>
    ValueTask<bool> TryRegisterAsync(
        string scope,
        string nonce,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken);
}
