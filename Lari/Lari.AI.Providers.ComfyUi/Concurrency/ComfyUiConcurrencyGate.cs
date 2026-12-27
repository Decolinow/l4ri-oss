using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Concurrency;

/// <summary>
/// Limits how many jobs run against one ComfyUI host at the same time: in this process, and across every replica when the
/// host registers a shared <see cref="IDistributedLockService"/> (each slot is then also a lease). The size of a host semaphore is
/// set by the host policy and is fixed by the first acquisition for that host; a scope (tenant) can hold a second,
/// smaller limit under its own key. The gate also serializes work on one prompt id, so a submit with the same
/// idempotency key never reaches the server twice at the same time.
/// </summary>
/// <param name="locks">The lock service shared by the replicas; <c>null</c> keeps the limits per process.</param>
public sealed class ComfyUiConcurrencyGate(IDistributedLockService? locks = null)
{
    private static readonly TimeSpan LeaseExpiry = TimeSpan.FromSeconds(60);

    /// <summary>The gate clients use when none is supplied.</summary>
    public static ComfyUiConcurrencyGate Shared { get; } = new();

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _hosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PromptLock> _prompts = new(StringComparer.Ordinal);

    /// <summary>
    /// Waits for a free slot on <paramref name="hostKey"/>. A wait longer than <paramref name="timeout"/> is a transient
    /// <see cref="ComfyUiErrorCategory.QueueFull"/> failure; nothing was sent to the server.
    /// </summary>
    public Task<IDisposable> AcquireAsync(
        string hostKey, int maxConcurrency, TimeSpan timeout, CancellationToken cancellationToken)
        => AcquireAsync(hostKey, maxConcurrency, null, 0, timeout, cancellationToken);

    /// <summary>
    /// Waits for a free slot on the host and, when <paramref name="scopeKey"/> is given, on the scope's own limit as
    /// well. The scope limit is taken first, so a scope that is at its limit never holds a host slot while it waits.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(
        string hostKey,
        int hostLimit,
        string? scopeKey,
        int scopeLimit,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        SemaphoreSlim? scope = null;
        if (scopeKey is not null)
        {
            scope = _hosts.GetOrAdd($"{hostKey}|scope|{scopeKey}", _ => new SemaphoreSlim(Math.Max(1, scopeLimit)));
            await WaitAsync(scope, deadline, cancellationToken).ConfigureAwait(false);
        }

        SemaphoreSlim? host = null;
        var leases = new List<IDistributedLockHandle>();
        TimeSpan Remaining()
        {
            var left = deadline - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            return left < TimeSpan.Zero ? TimeSpan.Zero : left;
        }

        try
        {
            var semaphore = _hosts.GetOrAdd(hostKey, _ => new SemaphoreSlim(Math.Max(1, hostLimit)));
            await WaitAsync(semaphore, Remaining(), cancellationToken).ConfigureAwait(false);
            host = semaphore;
            if (locks is not null)
            {
                // The scope lease first, as above, so a tenant at its limit holds no host lease while it waits.
                if (scopeKey is not null)
                {
                    leases.Add(await LeaseAsync($"{hostKey}|{scopeKey}", Math.Max(1, scopeLimit), Remaining(), cancellationToken).ConfigureAwait(false));
                }

                leases.Add(await LeaseAsync(hostKey, Math.Max(1, hostLimit), Remaining(), cancellationToken).ConfigureAwait(false));
            }

            return new Releaser(host, scope, leases);
        }
        catch
        {
            Releaser.Release(leases);
            host?.Release();
            scope?.Release();
            throw;
        }
    }

    // One lease per slot: the first free number up to the limit. The names carry a hash, so no address or tenant is stored.
    private async Task<IDistributedLockHandle> LeaseAsync(string key, int limit, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var name = "comfyui:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16).ToLowerInvariant();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var pause = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            for (var slot = 0; slot < limit; slot++)
            {
                if (await locks!.AcquireLockAsync($"{name}:{slot}", LeaseExpiry, cancellationToken).ConfigureAwait(false) is { } lease)
                {
                    return lease;
                }
            }

            var left = timeout - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                throw NoSlot();
            }

            await Task.Delay(left < pause ? left : pause, cancellationToken).ConfigureAwait(false);
            pause = TimeSpan.FromMilliseconds(Math.Min(pause.TotalMilliseconds * 2, 1000));
        }
    }

    /// <summary>
    /// Takes the exclusive lock of a prompt id. Work for the same id runs one at a time in this process; the lock
    /// is released when the returned object is disposed.
    /// </summary>
    public async Task<IDisposable> LockPromptAsync(string promptId, CancellationToken cancellationToken)
    {
        PromptLock entry;
        lock (_prompts)
        {
            if (!_prompts.TryGetValue(promptId, out entry!))
            {
                entry = new PromptLock();
                _prompts[promptId] = entry;
            }

            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseUser(promptId, entry);
            throw;
        }

        return new PromptReleaser(this, promptId, entry);
    }

    private void ReleaseUser(string promptId, PromptLock entry)
    {
        lock (_prompts)
        {
            if (--entry.Users == 0)
            {
                _prompts.Remove(promptId);
            }
        }
    }

    private static async Task WaitAsync(SemaphoreSlim semaphore, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!await semaphore.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            throw NoSlot();
        }
    }

    private static ComfyUiException NoSlot()
        => new("No concurrency slot for the ComfyUI host became free before the deadline.", ComfyUiErrorCategory.QueueFull);

    private sealed class PromptLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private sealed class PromptReleaser(ComfyUiConcurrencyGate gate, string promptId, PromptLock entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                entry.Semaphore.Release();
                gate.ReleaseUser(promptId, entry);
            }
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private readonly SemaphoreSlim? _scope;
        private readonly List<IDistributedLockHandle> _leases;
        private readonly CancellationTokenSource _stop = new();
        private int _released;

        public Releaser(SemaphoreSlim semaphore, SemaphoreSlim? scope, List<IDistributedLockHandle> leases)
        {
            _semaphore = semaphore;
            _scope = scope;
            _leases = leases;
            if (leases.Count > 0)
            {
                _ = RenewAsync(_stop.Token);
            }
        }

        // A job can outlive one lease; a replica that dies stops renewing and its slot frees itself.
        private async Task RenewAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var timer = new PeriodicTimer(LeaseExpiry / 3);
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    foreach (var lease in _leases)
                    {
                        await lease.RenewAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception)
            {
                // A renewal that fails lets the lease expire; the job itself goes on.
            }
        }

        public static void Release(IEnumerable<IDistributedLockHandle> leases)
        {
            foreach (var lease in leases)
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception)
                {
                    // The lease expires on its own.
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _stop.Cancel();
                _stop.Dispose();
                Release(_leases);
                _semaphore.Release();
                _scope?.Release();
            }
        }
    }
}
