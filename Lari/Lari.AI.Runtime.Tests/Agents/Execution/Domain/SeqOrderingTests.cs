using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Regression coverage for the ordering contract of <c>RunSequencer</c>: <c>NextAsync()</c>
/// must return a strictly increasing, unique value under concurrent
/// callers, or downstream sequence-based ordering/dedup (IRunEventBus,
/// the frontend's sequence+type dedup key) silently corrupts.
/// </summary>
public class SeqOrderingTests
{
    [Fact]
    public void Next_CalledConcurrently_ReturnsEveryValueExactlyOnce()
    {
        var seq = new RunSequencer();
        const int callsPerTask = 2_000;
        const int taskCount = 8;

        var results = new long[callsPerTask * taskCount];
        var index = 0;

        Parallel.For(0, taskCount, _ =>
        {
            for (var i = 0; i < callsPerTask; i++)
            {
                var slot = Interlocked.Increment(ref index) - 1;
                results[slot] = seq.NextAsync().AsTask().GetAwaiter().GetResult();
            }
        });

        var distinct = new HashSet<long>(results);
        Assert.Equal(results.Length, distinct.Count);
        Assert.Equal(results.Length, distinct.Max());
        Assert.Equal(1, distinct.Min());
    }

    [Fact]
    public async Task Next_CalledSequentially_ReturnsOneTwoThree()
    {
        var seq = new RunSequencer();

        Assert.Equal(1, await seq.NextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, await seq.NextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(3, await seq.NextAsync(TestContext.Current.CancellationToken));
    }
}
