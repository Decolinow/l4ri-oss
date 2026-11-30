using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// Covers S7.7: the in-memory adapters for <see cref="IRunStore"/> and
/// <see cref="IRunEventBus"/> used to grow without bound for the lifetime of the process.
/// </summary>
public sealed class InMemoryStoreRetentionTests
{
    [Fact]
    public async Task InMemoryRunStore_AppendStepAsync_CapsRetainedStepsInsteadOfGrowingForever()
    {
        var store = new InMemoryRunStore();
        var cancellationToken = TestContext.Current.CancellationToken;

        for (var i = 0; i < InMemoryRunStore.MaxRetainedSteps + 250; i++)
        {
            await store.AppendStepAsync(
                new RunStep(Guid.NewGuid(), i, "test-step", "{}", DateTimeOffset.UtcNow),
                cancellationToken);
        }

        Assert.Equal(InMemoryRunStore.MaxRetainedSteps, store.StepCountForTests);
    }

    [Fact]
    public async Task InMemoryRunEventBus_AfterCompletedRunRetentionExpires_ReplayNoLongerReturnsThatRunsEvents()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus(completedRunRetention: TimeSpan.FromMilliseconds(50));
        var runId = AgentRunId.Create();

        await eventBus.PublishAsync(Event(AgentRunEventType.RunStarted, 1), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.RunCompleted, 2), cancellationToken);

        // Eviction runs opportunistically inside PublishAsync, so a subsequent publish (for an
        // unrelated run) after the retention window has elapsed is what actually triggers it.
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        await eventBus.PublishAsync(
            Event(AgentRunEventType.RunStarted, 1, forRunId: AgentRunId.Create()), cancellationToken);

        Assert.Equal(0, await eventBus.GetLastSequenceAsync(runId, cancellationToken));

        // Evicted history means SubscribeAsync's replay phase yields nothing and falls through
        // to waiting on the live channel; forcing a short timeout and asserting the resulting
        // cancellation is how "replay was empty" is observed from the public API (there is no
        // production read path that exposes retained event counts directly).
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        await using var replay = eventBus
            .SubscribeAsync(runId, afterSequence: null, cts.Token)
            .GetAsyncEnumerator(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await replay.MoveNextAsync());

        AgentRunEvent Event(AgentRunEventType type, long sequence, AgentRunId? forRunId = null)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = forRunId ?? runId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }

    [Fact]
    public async Task InMemoryRunEventBus_WithinRetentionWindow_ReplayStillReturnsCompletedRunEvents()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus(completedRunRetention: TimeSpan.FromMinutes(10));
        var runId = AgentRunId.Create();

        await eventBus.PublishAsync(Event(AgentRunEventType.RunStarted, 1), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.RunCompleted, 2), cancellationToken);

        await using var replay = eventBus
            .SubscribeAsync(runId, afterSequence: null, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        Assert.True(await replay.MoveNextAsync());
        Assert.Equal(1, replay.Current.Sequence);
        Assert.True(await replay.MoveNextAsync());
        Assert.Equal(AgentRunEventType.RunCompleted, replay.Current.Type);

        AgentRunEvent Event(AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }
}
