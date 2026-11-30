using Lari.AI.Runtime.Billing.Generation;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// One cached resource (a store handle, a generator, a client) together with the number of in-flight users that hold a
/// lease on it. A slot is created by a cache, handed to a <see cref="RetiredResourceReaper"/> when the cache replaces,
/// removes or evicts it, and disposed by the reaper.
/// </summary>
internal sealed class ResourceSlot(object value)
{
    /// <summary>The cached resource.</summary>
    public object Value { get; } = value;

    // The three fields below are guarded by the lock of the reaper that owns the slot.
    internal int Leases;
    internal DateTimeOffset? RetiredAt;
    internal bool Disposed;
}

/// <summary>A hold on a <see cref="ResourceSlot"/>: the resource is not disposed while a lease is open. Disposing twice is harmless.</summary>
internal sealed class ResourceLease : IDisposable
{
    private readonly RetiredResourceReaper _reaper;
    private readonly ResourceSlot _slot;
    private int _released;

    internal ResourceLease(RetiredResourceReaper reaper, ResourceSlot slot)
    {
        _reaper = reaper;
        _slot = slot;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _reaper.Release(_slot);
        }
    }
}

/// <summary>
/// Disposes the resources that a tenant-aware cache no longer serves. A retired resource is disposed once, and only when
/// no lease holds it and a grace period has passed since it was retired: callers of the resolvers receive the resource
/// itself, not a lease, and may still be using it for a request that began before the replacement, so the grace period
/// covers them. Disposal runs on a background task, so a caller of a resolver never waits for it, and never throws:
/// a failure is logged as a warning. <see cref="DisposeAsync"/> (host shutdown) disposes everything that is left, waiting
/// for it, regardless of leases and grace period.
/// </summary>
internal sealed class RetiredResourceReaper : IAsyncDisposable
{
    /// <summary>The default time a retired resource stays alive for requests that already hold it.</summary>
    internal static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan MinimumSweepInterval = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly List<ResourceSlot> _retired = [];
    private readonly HashSet<Task> _pending = [];
    private readonly TimeSpan _grace;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private ITimer? _timer;
    private bool _closed;

    public RetiredResourceReaper(TimeSpan? grace, TimeProvider? clock, ILogger? logger)
    {
        _grace = grace ?? DefaultGrace;
        if (_grace < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(grace), "The retire grace period cannot be negative.");
        }

        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Number of retired resources that are not disposed yet (for tests and diagnostics).</summary>
    internal int RetiredCount
    {
        get { lock (_gate) return _retired.Count; }
    }

    /// <summary>Opens a lease on a slot that is still served by its cache. The cache calls this under its own lock.</summary>
    internal ResourceLease Acquire(ResourceSlot slot)
    {
        lock (_gate)
        {
            slot.Leases++;
        }

        return new ResourceLease(this, slot);
    }

    internal void Release(ResourceSlot slot)
    {
        lock (_gate)
        {
            slot.Leases--;
        }

        Sweep();
    }

    /// <summary>The cache no longer serves the slot: dispose it once nothing holds it and the grace period has passed.</summary>
    internal void Retire(ResourceSlot slot)
    {
        var disposeNow = false;
        lock (_gate)
        {
            if (_closed)
            {
                disposeNow = true;
            }
            else if (!slot.Disposed && slot.RetiredAt is null)
            {
                slot.RetiredAt = _clock.GetUtcNow();
                _retired.Add(slot);
            }
        }

        if (disposeNow)
        {
            StartDispose(slot);
        }
        else
        {
            Sweep();
        }
    }

    /// <summary>Disposes a slot that was never served to a caller (a lost creation race), without a grace period.</summary>
    internal void Discard(ResourceSlot slot) => StartDispose(slot);

    /// <summary>Disposes the retired slots that are free and past the grace period, and re-arms the sweep timer while any is left.</summary>
    internal void Sweep()
    {
        List<ResourceSlot>? due = null;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            var now = _clock.GetUtcNow();
            for (var i = _retired.Count - 1; i >= 0; i--)
            {
                var slot = _retired[i];
                if (slot.Leases <= 0 && now - slot.RetiredAt!.Value >= _grace)
                {
                    (due ??= []).Add(slot);
                    _retired.RemoveAt(i);
                }
            }

            if (_retired.Count > 0)
            {
                var interval = _grace > MinimumSweepInterval ? _grace : MinimumSweepInterval;
                if (_timer is null)
                {
                    _timer = _clock.CreateTimer(static state => ((RetiredResourceReaper)state!).Sweep(), this, interval, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _timer.Change(interval, Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (due is not null)
        {
            foreach (var slot in due)
            {
                StartDispose(slot);
            }
        }
    }

    /// <summary>Waits for the disposals that are running now (for tests).</summary>
    internal Task SettleAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pending];
        }

        return Task.WhenAll(pending);
    }

    /// <summary>Disposes every retired slot and waits for all disposals, whatever the leases and the grace period. Used at host shutdown.</summary>
    public async ValueTask DisposeAsync()
    {
        List<ResourceSlot> remaining;
        ITimer? timer;
        lock (_gate)
        {
            _closed = true;
            remaining = [.. _retired];
            _retired.Clear();
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
        foreach (var slot in remaining)
        {
            StartDispose(slot);
        }

        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pending];
        }

        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private void StartDispose(ResourceSlot slot)
    {
        lock (_gate)
        {
            if (slot.Disposed)
            {
                return;
            }

            slot.Disposed = true;
        }

        var task = Task.Run(() => DisposeValueAsync(slot.Value));
        lock (_gate)
        {
            _pending.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_gate)
                {
                    _pending.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task DisposeValueAsync(object value)
    {
        // A cost-recording wrapper is not disposable itself; the client it wraps owns the resources.
        var target = value is GenerationCostRecording.IRecordingClient recording ? recording.Core.Inner : value;
        try
        {
            switch (target)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
        catch (Exception exception)
        {
            // Disposing is best effort: it must never fail the call that replaced the resource, nor host shutdown.
            _logger?.LogWarning(exception, "Disposing the retired tenant module resource {ResourceType} failed", target.GetType().Name);
        }
    }
}
