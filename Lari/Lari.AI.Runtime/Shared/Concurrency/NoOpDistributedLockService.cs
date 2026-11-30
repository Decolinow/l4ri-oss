using Lari.AI.Core.Shared.Concurrency;

namespace Lari.AI.Runtime.Shared.Concurrency;

/// <summary>
/// Default single-node lock service: every acquisition succeeds and every
/// renewal succeeds, since there is no other node to contend with.
/// </summary>
public sealed class NoOpDistributedLockService : IDistributedLockService
{
    /// <inheritdoc />
    public Task<IDistributedLockHandle?> AcquireLockAsync(
        string resourceKey,
        TimeSpan? expiry = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IDistributedLockHandle?>(
            new NoOpLockHandle(resourceKey, expiry ?? TimeSpan.FromMinutes(5)));

    private sealed class NoOpLockHandle(string resourceKey, TimeSpan expiry) : IDistributedLockHandle
    {
        public string ResourceKey { get; } = resourceKey;
        public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
        public TimeSpan Expiry { get; } = expiry;

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
