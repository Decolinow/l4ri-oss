using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>
/// The highest event sequence this process has handed out for each run. A live run numbers its events with an in-process counter that
/// is seeded once from the bus; a background action publishes its own events (decision, start, end) on that run's stream from another
/// thread while the run may still be emitting. Both draw their numbers from the same <see cref="RunSequenceCounter"/>, so no two events
/// of a run share a sequence and a client that reconnects with an after-sequence cursor cannot skip one.
/// </summary>
/// <remarks>
/// Process-local, like <see cref="Lari.AI.Runtime.Runs.Orchestration.RunOwnershipRegistry"/>: it makes the numbers of the publishers of one
/// process unique. A run executed by a different process than the background action (a distributed worker and an API node) is covered by
/// a shared <see cref="Lari.AI.Core.Runs.Ports.IRunEventSequenceAllocator"/> (Redis), which both draw from. <see cref="RunSequenceCounter.EnsureAtLeast"/> raises a counter to what the bus and
/// the event history already hold, so a resumed run never numbers below them. Counters idle for a long time are dropped from the
/// ledger; a holder keeps working on its own counter, and a run that comes back after that is re-seeded from the bus, so eviction
/// can only leave a gap, never a duplicate.
/// </remarks>
public sealed class RunSequenceLedger
{
    private static readonly long IdleRetentionMs = (long)TimeSpan.FromHours(2).TotalMilliseconds;
    private static readonly long SweepIntervalMs = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;

    private readonly ConcurrentDictionary<Guid, RunSequenceCounter> _counters = new();
    private long _nextSweepAt = Environment.TickCount64 + SweepIntervalMs;

    /// <summary>The ledger shared by every runtime and notifier of the process that is not given its own.</summary>
    public static RunSequenceLedger Default { get; } = new();

    /// <summary>The counter of <paramref name="runId"/>, created at 0 when this process has not numbered an event of the run yet.</summary>
    public RunSequenceCounter For(AgentRunId runId)
    {
        var now = Environment.TickCount64;
        SweepIfDue(now);
        var counter = _counters.GetOrAdd(runId.Value, static _ => new RunSequenceCounter());
        counter.MarkUsed(now);
        return counter;
    }

    private void SweepIfDue(long now)
    {
        var due = Volatile.Read(ref _nextSweepAt);
        if (now < due || Interlocked.CompareExchange(ref _nextSweepAt, now + SweepIntervalMs, due) != due)
        {
            return;
        }

        foreach (var pair in _counters)
        {
            if (now - pair.Value.LastUsedMs > IdleRetentionMs)
            {
                _counters.TryRemove(pair);
            }
        }
    }
}

/// <summary>The sequence counter of one run in one process; safe for concurrent use.</summary>
public sealed class RunSequenceCounter
{
    private long _value;
    private long _lastUsedMs = Environment.TickCount64;

    internal long LastUsedMs => Volatile.Read(ref _lastUsedMs);

    internal void MarkUsed(long nowMs) => Volatile.Write(ref _lastUsedMs, nowMs);

    /// <summary>The highest number handed out so far (or the floor it was raised to).</summary>
    public long Current => Volatile.Read(ref _value);

    /// <summary>The next sequence: strictly above every number handed out before, across threads.</summary>
    public long Next()
    {
        MarkUsed(Environment.TickCount64);
        return Interlocked.Increment(ref _value);
    }

    /// <summary>Raises the counter to at least <paramref name="sequence"/>; never lowers it.</summary>
    public void EnsureAtLeast(long sequence)
    {
        long current;
        do
        {
            current = Volatile.Read(ref _value);
            if (current >= sequence)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _value, sequence, current) != current);
    }
}
