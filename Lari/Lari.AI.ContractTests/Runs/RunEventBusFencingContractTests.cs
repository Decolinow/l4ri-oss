using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract of the fenced members of <see cref="IRunEventBus"/> (<c>TryPublishAsync</c>, <c>TryFenceAsync</c>) that
/// every bus implementing run fencing must satisfy, independent of backing storage. Subclass and implement
/// <see cref="CreateBusAsync"/>; return <c>null</c> when the backing infrastructure is not reachable, and the tests skip.
/// </summary>
public abstract class RunEventBusFencingContractTests : IAsyncLifetime
{
    private IRunEventBus? _bus;

    protected abstract Task<IRunEventBus?> CreateBusAsync();

    /// <summary>Override to release adapter-specific resources after each test.</summary>
    protected virtual ValueTask DisposeBusAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _bus = await CreateBusAsync();

    public ValueTask DisposeAsync() => DisposeBusAsync();

    private static AgentRunEvent Event(AgentRunId runId, AgentRunEventType type, long sequence)
        => new(type, $"event {sequence}", DateTimeOffset.UtcNow) { RunId = runId, Sequence = sequence };

    private IRunEventBus RequireBus()
    {
        if (_bus is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _bus;
    }

    [Fact]
    public async Task TryPublishAsync_WithTheCurrentToken_PublishesTheEvent()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();

        Assert.True(await bus.TryPublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), fencingToken: 2, TestContext.Current.CancellationToken));

        Assert.Equal(1, await bus.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryPublishAsync_WithAStaleToken_PublishesNothing()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();
        await bus.TryPublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), fencingToken: 3, TestContext.Current.CancellationToken);

        var accepted = await bus.TryPublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2), fencingToken: 2, TestContext.Current.CancellationToken);

        Assert.False(accepted);
        Assert.Equal(1, await bus.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryFenceAsync_ShutsOutThePreviousHolderBeforeItsNextPublication()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();
        await bus.TryPublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), fencingToken: 1, TestContext.Current.CancellationToken);

        // The new holder takes the run over, and has not published anything yet.
        Assert.True(await bus.TryFenceAsync(runId, fencingToken: 2, TestContext.Current.CancellationToken));

        Assert.False(await bus.TryPublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2), fencingToken: 1, TestContext.Current.CancellationToken));
        Assert.True(await bus.TryPublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2), fencingToken: 2, TestContext.Current.CancellationToken));
        Assert.Equal(2, await bus.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryFenceAsync_WithALowerToken_IsRefused()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();
        await bus.TryFenceAsync(runId, fencingToken: 5, TestContext.Current.CancellationToken);

        Assert.False(await bus.TryFenceAsync(runId, fencingToken: 4, TestContext.Current.CancellationToken));
        Assert.True(await bus.TryFenceAsync(runId, fencingToken: 5, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryPublishAsync_WithoutAToken_IsNeverRefused()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();
        await bus.TryFenceAsync(runId, fencingToken: 9, TestContext.Current.CancellationToken);

        Assert.True(await bus.TryPublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), RunFencing.Unfenced, TestContext.Current.CancellationToken));
        Assert.True(await bus.TryFenceAsync(runId, RunFencing.Unfenced, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SequencesStrictlyIncreaseAcrossATakeover()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();
        var published = new List<long>();

        // Worker 1 (token 1) publishes 1 and 2; worker 2 takes over (token 2) and continues; worker 1 wakes up and tries 3.
        foreach (var sequence in new long[] { 1, 2 })
        {
            Assert.True(await bus.TryPublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, sequence), 1, TestContext.Current.CancellationToken));
            published.Add(sequence);
        }

        Assert.True(await bus.TryFenceAsync(runId, 2, TestContext.Current.CancellationToken));
        var next = await bus.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken) + 1;
        Assert.True(await bus.TryPublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, next), 2, TestContext.Current.CancellationToken));
        published.Add(next);
        Assert.False(await bus.TryPublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 3), 1, TestContext.Current.CancellationToken));

        Assert.Equal([1L, 2L, 3L], published);
        Assert.Equal(3, await bus.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryPublishAsync_WithTwoWritersInParallel_NeverRefusesTheHigherTokenAndShutsOutTheLowerOne()
    {
        var bus = RequireBus();
        var runId = AgentRunId.Create();
        await bus.TryFenceAsync(runId, 1, TestContext.Current.CancellationToken);
        var acceptedOfTwo = 0;

        async Task Writer(long token, long first)
        {
            for (var i = 0; i < 30; i++)
            {
                var accepted = await bus.TryPublishAsync(
                    Event(runId, AgentRunEventType.OutputDeltaProduced, first + i), token, TestContext.Current.CancellationToken);
                if (token == 2 && accepted)
                {
                    Interlocked.Increment(ref acceptedOfTwo);
                }
            }
        }

        await Task.WhenAll(Writer(1, 1000), Writer(2, 2000));

        Assert.Equal(30, acceptedOfTwo);
        Assert.False(await bus.TryPublishAsync(
            Event(runId, AgentRunEventType.OutputDeltaProduced, 3000), fencingToken: 1, TestContext.Current.CancellationToken));
    }
}
