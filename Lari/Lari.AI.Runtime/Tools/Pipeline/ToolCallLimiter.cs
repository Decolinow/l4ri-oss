using Lari.AI.Core.Tools.Domain;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// Per-process limits on one tool for one tenant: how many calls run at once and how many may start in a minute. A call that
/// would exceed a limit is refused at once; nothing waits. The limits live in memory, so with several nodes the effective limit
/// is the configured one multiplied by the number of nodes.
/// </summary>
internal sealed class ToolCallLimiter(TimeProvider? clock = null)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Tenant, string Tool), State> _states = new();

    /// <summary>
    /// Takes a place for one call. Returns <c>false</c> with the reason when a limit is reached. On success
    /// <paramref name="lease"/> is released when the call ends; it is <c>null</c> when the tool has no limit.
    /// </summary>
    public bool TryEnter(string tenantId, ToolDescriptor descriptor, out IDisposable? lease, out string? reason)
    {
        lease = null;
        reason = null;
        var maxConcurrency = descriptor.MaxConcurrency is > 0 ? descriptor.MaxConcurrency : null;
        var maxPerMinute = descriptor.MaxCallsPerMinute is > 0 ? descriptor.MaxCallsPerMinute : null;
        if (maxConcurrency is null && maxPerMinute is null)
        {
            return true;
        }

        var state = _states.GetOrAdd((tenantId, descriptor.Name.ToLowerInvariant()), static _ => new State());
        var now = _clock.GetUtcNow();
        lock (state)
        {
            while (state.Starts.Count > 0 && now - state.Starts.Peek() >= Window)
            {
                state.Starts.Dequeue();
            }

            if (maxPerMinute is { } perMinute && state.Starts.Count >= perMinute)
            {
                reason = "rate";
                return false;
            }

            if (maxConcurrency is { } concurrency && state.InFlight >= concurrency)
            {
                reason = "concurrency";
                return false;
            }

            state.Starts.Enqueue(now);
            state.InFlight++;
        }

        lease = new Lease(state);
        return true;
    }

    private sealed class State
    {
        public int InFlight;

        public Queue<DateTimeOffset> Starts { get; } = new();
    }

    private sealed class Lease(State state) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                lock (state)
                {
                    state.InFlight--;
                }
            }
        }
    }
}
