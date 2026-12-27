using System.Collections.Concurrent;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Core.Tools.Limits;

/// <summary>
/// The default <see cref="IToolCallLimiter"/>: per-process limits on one tool for one tenant, how many calls run at once and how many may
/// start in a minute. A call that would exceed a limit is refused at once; nothing waits. The counts live in memory, so with several
/// replicas the effective limit is the configured one multiplied by the number of replicas; register the Redis limiter
/// (<c>AddLariRedisDistribution</c>) to make the limit hold across them.
/// </summary>
public sealed class InMemoryToolCallLimiter(TimeProvider? clock = null) : IToolCallLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Tenant, string Tool), State> _states = new();

    /// <inheritdoc />
    public ValueTask<ToolCallPermit> TryEnterAsync(string tenantId, ToolDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var maxConcurrency = descriptor.MaxConcurrency is > 0 ? descriptor.MaxConcurrency : null;
        var maxPerMinute = descriptor.MaxCallsPerMinute is > 0 ? descriptor.MaxCallsPerMinute : null;
        if (maxConcurrency is null && maxPerMinute is null)
        {
            return ValueTask.FromResult(ToolCallPermit.Unlimited);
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
                return ValueTask.FromResult(ToolCallPermit.Refused(ToolCallPermit.RateReason));
            }

            if (maxConcurrency is { } concurrency && state.InFlight >= concurrency)
            {
                return ValueTask.FromResult(ToolCallPermit.Refused(ToolCallPermit.ConcurrencyReason));
            }

            state.Starts.Enqueue(now);
            state.InFlight++;
        }

        return ValueTask.FromResult(ToolCallPermit.Granted(() =>
        {
            lock (state)
            {
                state.InFlight--;
            }

            return ValueTask.CompletedTask;
        }));
    }

    private sealed class State
    {
        public int InFlight;

        public Queue<DateTimeOffset> Starts { get; } = new();
    }
}
