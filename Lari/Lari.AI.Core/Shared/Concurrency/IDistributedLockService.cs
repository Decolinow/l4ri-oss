namespace Lari.AI.Core.Shared.Concurrency;

/// <summary>Takes locks that are shared by every node of a deployment.</summary>
public interface IDistributedLockService
{
    /// <summary>
    /// Takes the lock for the resource; returns <c>null</c> when the lock could not be taken. The lock expires after <paramref name="expiry"/> unless it is renewed; <c>null</c> uses the implementation default.
    /// </summary>
    Task<IDistributedLockHandle?> AcquireLockAsync(
        string resourceKey,
        TimeSpan? expiry = null,
        CancellationToken cancellationToken = default);
}

/// <summary>A held distributed lock. Disposing it releases it.</summary>
public interface IDistributedLockHandle : IDisposable, IAsyncDisposable
{
    /// <summary>The locked resource.</summary>
    string ResourceKey { get; }

    /// <summary>Token that identifies the owner of the lock.</summary>
    string OwnerToken { get; }

    /// <summary>How long the lock lasts without a renewal.</summary>
    TimeSpan Expiry { get; }

    /// <summary>
    /// The fencing token (epoch) of this acquisition: a number that is strictly greater than the token of every
    /// earlier acquisition of the same <see cref="ResourceKey"/>, and that stays the same for the life of the handle,
    /// across renewals. A worker passes it along with the writes it makes under the lease, and a store that
    /// implements fencing refuses a write whose token is lower than one it has already seen, so a worker whose lease
    /// was taken over cannot write any more (see the run fencing notes in <c>docs/runtime/execution-loop.md</c>).
    /// <c>0</c>, the default, means this lock service does not issue tokens: writes carrying it are never refused.
    /// </summary>
    /// <remarks>A default interface member, so a lock service written before fencing existed compiles and behaves as before.</remarks>
    long FencingToken => 0;

    /// <summary>Extends the lock by its expiry; <c>false</c> when the lock was lost.</summary>
    Task<bool> RenewAsync(CancellationToken cancellationToken = default);

    /// <summary>Releases the lock.</summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default);
}
