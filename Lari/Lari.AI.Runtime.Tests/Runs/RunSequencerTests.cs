using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs;

public sealed class RunSequencerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LocalMode_CompletesSynchronously()
    {
        var sequencer = new RunSequencer(initial: 5);

        var first = sequencer.NextAsync(Ct);
        var firstCompleted = first.IsCompletedSuccessfully;
        var second = sequencer.NextAsync(Ct);
        var secondCompleted = second.IsCompletedSuccessfully;

        Assert.True(firstCompleted);
        Assert.True(secondCompleted);
        Assert.Equal(6, await first);
        Assert.Equal(7, await second);
        Assert.False(sequencer.IsShared);
    }

    [Fact]
    public async Task ALocalAllocatorKeepsTheLocalCounter()
    {
        var runId = AgentRunId.Create();
        var allocator = new LocalRunEventSequenceAllocator(new RunSequenceLedger());
        var sequencer = new RunSequencer(runId, new RunSequenceCounter(), 3, allocator);

        Assert.False(sequencer.IsShared);
        Assert.Equal(4, await sequencer.NextAsync(Ct));
    }

    [Fact]
    public async Task ASharedAllocatorNumbersEveryEventAboveTheOwnersHighWaterMark()
    {
        var runId = AgentRunId.Create();
        var shared = new FakeSharedAllocator();
        var sequencer = new RunSequencer(runId, new RunSequenceCounter(), 10, shared);

        var first = await sequencer.NextAsync(Ct);
        // Another process draws from the same allocator between the owner's events.
        var foreign = await shared.NextAsync(runId, 0, Ct);
        var second = await sequencer.NextAsync(Ct);

        Assert.True(sequencer.IsShared);
        Assert.Equal(11, first);
        Assert.Equal(12, foreign);
        Assert.Equal(13, second);
        Assert.Equal(10, shared.Floors[0]);
        Assert.Equal(11, shared.Floors[2]);
    }

    [Fact]
    public async Task SharedModeNeverHandsOutTheSameNumberTwoOwnersAndANotifierDraw()
    {
        var runId = AgentRunId.Create();
        var shared = new FakeSharedAllocator();
        var owner = new RunSequencer(runId, new RunSequenceCounter(), 0, shared);
        var results = new ConcurrentBag<long>();

        await Task.WhenAll(
            Task.Run(async () => { for (var i = 0; i < 500; i++) results.Add(await owner.NextAsync(Ct)); }, Ct),
            Task.Run(async () => { for (var i = 0; i < 500; i++) results.Add(await shared.NextAsync(runId, 0, Ct)); }, Ct));

        Assert.Equal(1_000, results.Distinct().Count());
        Assert.Equal(1_000, results.Max());
    }

    private sealed class FakeSharedAllocator : IRunEventSequenceAllocator
    {
        private readonly object _gate = new();
        private long _value;

        public List<long> Floors { get; } = [];

        public ValueTask<long> NextAsync(AgentRunId runId, long atLeast, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                Floors.Add(atLeast);
                _value = Math.Max(_value, atLeast) + 1;
                return ValueTask.FromResult(_value);
            }
        }
    }
}
