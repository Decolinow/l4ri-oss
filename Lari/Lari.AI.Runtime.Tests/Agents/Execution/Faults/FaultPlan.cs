using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>
/// Says when a decorated store or bus fails. Calls are counted per member name; the Nth call of a member
/// throws the configured error, and, when the switch is on, any call made with a cancelled token throws a cancellation.
/// </summary>
internal sealed class FaultPlan
{
    private readonly ConcurrentDictionary<string, CallCounter> _counts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int NthCall, Exception? Error)> _failures = new(StringComparer.Ordinal);
    private volatile bool _throwWhenTokenIsCancelled;

    /// <summary>Makes the <paramref name="nthCall"/> call (1-based) of <paramref name="member"/> throw.</summary>
    public FaultPlan FailOn(string member, int nthCall, Exception? error = null)
    {
        _failures[member] = (nthCall, error);
        return this;
    }

    /// <summary>When on, a call made with an already cancelled token throws <see cref="OperationCanceledException"/>.</summary>
    public FaultPlan ThrowWhenTokenIsCancelled(bool on)
    {
        _throwWhenTokenIsCancelled = on;
        return this;
    }

    /// <summary>How many times <paramref name="member"/> was called.</summary>
    public int CallsOf(string member)
        => _counts.TryGetValue(member, out var counter) ? Volatile.Read(ref counter.Value) : 0;

    public void Check(string member, CancellationToken token)
    {
        var counter = _counts.GetOrAdd(member, _ => new CallCounter());
        var call = Interlocked.Increment(ref counter.Value);

        if (_failures.TryGetValue(member, out var failure) && failure.NthCall == call)
        {
            throw failure.Error ?? new InvalidOperationException("injected");
        }

        if (_throwWhenTokenIsCancelled && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private sealed class CallCounter
    {
        public int Value;
    }
}
