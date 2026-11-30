using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract every <see cref="IRunEventSequenceAllocator"/> must satisfy. Two allocators over the same backing store stand
/// for two processes publishing on one run: they must never hand out the same number.
/// </summary>
public abstract class RunEventSequenceAllocatorContractTests : IAsyncLifetime
{
    private (IRunEventSequenceAllocator First, IRunEventSequenceAllocator Second)? _allocators;

    /// <summary>Two allocators over one backing store (two processes); null when the backend is unavailable.</summary>
    protected abstract Task<(IRunEventSequenceAllocator First, IRunEventSequenceAllocator Second)?> CreateAllocatorsAsync();

    protected virtual ValueTask DisposeAllocatorsAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _allocators = await CreateAllocatorsAsync();

    public ValueTask DisposeAsync() => DisposeAllocatorsAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (IRunEventSequenceAllocator First, IRunEventSequenceAllocator Second) Allocators
    {
        get
        {
            Assert.SkipWhen(_allocators is null, "The backing infrastructure for this allocator is not available.");
            return _allocators!.Value;
        }
    }

    [Fact]
    public async Task Next_IsStrictlyIncreasing()
    {
        var allocator = Allocators.First;
        var runId = AgentRunId.Create();

        var previous = 0L;
        for (var i = 0; i < 50; i++)
        {
            var next = await allocator.NextAsync(runId, 0, Ct);
            Assert.True(next > previous);
            previous = next;
        }

        Assert.Equal(50, previous);
    }

    [Fact]
    public async Task AtLeast_RaisesTheFloor()
    {
        var allocator = Allocators.First;
        var runId = AgentRunId.Create();
        Assert.Equal(1, await allocator.NextAsync(runId, 0, Ct));

        Assert.Equal(101, await allocator.NextAsync(runId, 100, Ct));
        // A lower floor never lowers it.
        Assert.Equal(102, await allocator.NextAsync(runId, 5, Ct));
    }

    [Fact]
    public async Task TwoAllocators_10000EachNeverCollide()
    {
        var (first, second) = Allocators;
        var runId = AgentRunId.Create();
        var seen = new ConcurrentBag<long>();

        await Task.WhenAll(
            Task.Run(async () => { for (var i = 0; i < 10_000; i++) seen.Add(await first.NextAsync(runId, 0, Ct)); }, Ct),
            Task.Run(async () => { for (var i = 0; i < 10_000; i++) seen.Add(await second.NextAsync(runId, 0, Ct)); }, Ct));

        Assert.Equal(20_000, seen.Count);
        Assert.Equal(20_000, seen.Distinct().Count());
        Assert.Equal(20_000, seen.Max());
    }

    [Fact]
    public async Task RunsAreIndependent()
    {
        var allocator = Allocators.First;
        var a = AgentRunId.Create();
        var b = AgentRunId.Create();

        await allocator.NextAsync(a, 0, Ct);
        await allocator.NextAsync(a, 0, Ct);

        Assert.Equal(1, await allocator.NextAsync(b, 0, Ct));
        Assert.Equal(3, await allocator.NextAsync(a, 0, Ct));
    }
}
