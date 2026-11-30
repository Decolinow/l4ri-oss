using System.Collections.Concurrent;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Concurrency;

/// <summary>
/// Limits how many jobs of this process run against one ComfyUI host at the same time. The size of a host semaphore is
/// set by the host policy and is fixed by the first acquisition for that host; a scope (tenant) can hold a second,
/// smaller limit under its own key. The gate also serializes work on one prompt id, so a submit with the same
/// idempotency key never reaches the server twice at the same time.
/// </summary>
public sealed class ComfyUiConcurrencyGate
{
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

        try
        {
            var host = _hosts.GetOrAdd(hostKey, _ => new SemaphoreSlim(Math.Max(1, hostLimit)));
            var remaining = deadline - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            await WaitAsync(host, remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining, cancellationToken).ConfigureAwait(false);
            return new Releaser(host, scope);
        }
        catch
        {
            scope?.Release();
            throw;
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
            throw new ComfyUiException(
                "No concurrency slot for the ComfyUI host became free before the deadline.",
                ComfyUiErrorCategory.QueueFull);
        }
    }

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

    private sealed class Releaser(SemaphoreSlim semaphore, SemaphoreSlim? scope) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
                scope?.Release();
            }
        }
    }
}
