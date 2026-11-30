using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>
/// The default <see cref="IRunEventSequenceAllocator"/>: the process-wide counter of the run (<see cref="RunSequenceLedger"/>), raised
/// to the caller's floor. It makes the numbers of every publisher of one process unique; it is not shared with other processes.
/// </summary>
public sealed class LocalRunEventSequenceAllocator(RunSequenceLedger? ledger = null) : IRunEventSequenceAllocator
{
    private readonly RunSequenceLedger _ledger = ledger ?? RunSequenceLedger.Default;

    /// <inheritdoc />
    public bool IsShared => false;

    /// <inheritdoc />
    public ValueTask<long> NextAsync(AgentRunId runId, long atLeast, CancellationToken cancellationToken = default)
    {
        var counter = _ledger.For(runId);
        counter.EnsureAtLeast(atLeast);
        return ValueTask.FromResult(counter.Next());
    }
}

/// <summary>
/// Numbers the events of one live run: strictly increasing and unique under concurrent callers (<see cref="RunSequenceCounter"/>
/// is atomic), or the sequence-based ordering of <see cref="IRunEventBus"/> and the de-duplication of the frontend would silently
/// corrupt. In local mode (the default) <see cref="NextAsync"/> completes synchronously and draws from the process-wide counter of the
/// run, so a background action that publishes on the same run's stream draws from the same numbers. In shared mode (a Redis allocator,
/// used only for an agent that has a background tool, the one case where another process publishes for the run) every number comes
/// from the shared allocator, floored at this run's own high-water mark.
/// </summary>
internal sealed class RunSequencer
{
    private readonly AgentRunId _runId;
    private readonly RunSequenceCounter _counter;
    private readonly IRunEventSequenceAllocator? _shared;
    private long _highWater;

    public RunSequencer(long initial = 0)
        : this(new RunSequenceCounter(), initial)
    {
    }

    /// <summary>Numbers from <paramref name="counter"/>, seeded to at least <paramref name="initial"/> (local mode).</summary>
    public RunSequencer(RunSequenceCounter counter, long initial)
        : this(AgentRunId.Empty, counter, initial, null)
    {
    }

    /// <summary>
    /// Numbers the events of <paramref name="runId"/>. A <paramref name="shared"/> allocator that is really shared is used for every
    /// number; null or a process-local one keeps the local counter.
    /// </summary>
    public RunSequencer(AgentRunId runId, RunSequenceCounter counter, long initial, IRunEventSequenceAllocator? shared)
    {
        _runId = runId;
        _counter = counter;
        _counter.EnsureAtLeast(initial);
        _highWater = initial;
        _shared = shared is { IsShared: true } ? shared : null;
    }

    /// <summary>True when numbers come from a shared allocator (one round trip each).</summary>
    public bool IsShared => _shared is not null;

    /// <summary>The next sequence of the run, strictly above every number handed out before.</summary>
    public ValueTask<long> NextAsync(CancellationToken cancellationToken = default)
        => _shared is null ? ValueTask.FromResult(_counter.Next()) : NextSharedAsync(cancellationToken);

    private async ValueTask<long> NextSharedAsync(CancellationToken cancellationToken)
    {
        var floor = Math.Max(Volatile.Read(ref _highWater), _counter.Current);
        var next = await _shared!.NextAsync(_runId, floor, cancellationToken).ConfigureAwait(false);
        _counter.EnsureAtLeast(next);
        long seen;
        do
        {
            seen = Volatile.Read(ref _highWater);
        }
        while (next > seen && Interlocked.CompareExchange(ref _highWater, next, seen) != seen);
        return next;
    }
}
