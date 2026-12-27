using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Infrastructure.InMemory;

public sealed class RunEventBusTests
{
    [Fact]
    public async Task ASubscriberThatStopsReadingEndsWithAnErrorAfterItsBufferAndCanResumeFromTheLastSequence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus(TimeSpan.FromMinutes(10), subscriberCapacity: 3);
        var runId = AgentRunId.Create();
        await using var slow = eventBus.SubscribeAsync(runId, cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
        var firstMove = slow.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(1), cancellationToken);
        Assert.True(await firstMove);

        // Nothing is read now: three events fill the buffer, the fourth overflows it.
        for (var sequence = 2L; sequence <= 5; sequence++)
        {
            await eventBus.PublishAsync(Event(sequence), cancellationToken);
        }

        var received = new List<long> { slow.Current.Sequence };
        await Assert.ThrowsAsync<Lari.AI.Core.Runs.Ports.RunEventSubscriberFellBehindException>(async () =>
        {
            while (await slow.MoveNextAsync())
            {
                received.Add(slow.Current.Sequence);
            }
        });
        Assert.Equal([1L, 2, 3, 4], received);

        // The history is whole: subscribing again from the last sequence seen gets the rest.
        await eventBus.PublishAsync(Event(6, AgentRunEventType.RunCompleted), cancellationToken);
        var resumed = new List<long>();
        await foreach (var evt in eventBus.SubscribeAsync(runId, afterSequence: 4, cancellationToken))
        {
            resumed.Add(evt.Sequence);
        }

        Assert.Equal([5L, 6], resumed);

        AgentRunEvent Event(long sequence, AgentRunEventType type = AgentRunEventType.OutputDeltaProduced)
            => new(type, "x", DateTimeOffset.UtcNow) { RunId = runId, TenantId = "tenant-1", Sequence = sequence };
    }

    [Fact]
    public async Task SubscribeAsync_StreamsLiveEventsAndReplaysAfterSequence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var runId = AgentRunId.Create();
        await using var live = eventBus
            .SubscribeAsync(runId, cancellationToken: cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        var firstMove = live.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(AgentRunEventType.RunStarted, 1), cancellationToken);
        Assert.True(await firstMove);
        Assert.Equal(1, live.Current.Sequence);

        var terminalMove = live.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(AgentRunEventType.RunCompleted, 2), cancellationToken);
        Assert.True(await terminalMove);
        Assert.Equal(AgentRunEventType.RunCompleted, live.Current.Type);
        Assert.False(await live.MoveNextAsync());

        await using var replay = eventBus
            .SubscribeAsync(runId, afterSequence: 1, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        Assert.True(await replay.MoveNextAsync());
        Assert.Equal(2, replay.Current.Sequence);
        Assert.False(await replay.MoveNextAsync());

        AgentRunEvent Event(AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }

    [Fact]
    public async Task SubscribeAsync_ReplaysReasoningDeltaEventsMixedWithOtherEventTypes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var runId = AgentRunId.Create();

        await eventBus.PublishAsync(Event(AgentRunEventType.RunStarted, 1, null), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.ReasoningDeltaProduced, 2, "Weighing the "), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.ReasoningDeltaProduced, 3, "options."), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.OutputDeltaProduced, 4, "The answer."), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.RunCompleted, 5, null), cancellationToken);

        var replayed = await eventBus
            .SubscribeAsync(runId, afterSequence: 1, cancellationToken)
            .ToListAsync(cancellationToken);

        var reasoningEvents = replayed.Where(e => e.Type == AgentRunEventType.ReasoningDeltaProduced).ToList();
        Assert.Equal(2, reasoningEvents.Count);
        Assert.Equal("Weighing the ", reasoningEvents[0].Data);
        Assert.Equal("options.", reasoningEvents[1].Data);
        // Ordering relative to the surrounding event types must survive replay.
        Assert.Equal(
            [AgentRunEventType.ReasoningDeltaProduced, AgentRunEventType.ReasoningDeltaProduced, AgentRunEventType.OutputDeltaProduced, AgentRunEventType.RunCompleted],
            replayed.Select(e => e.Type));

        AgentRunEvent Event(AgentRunEventType type, long sequence, string? data)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-1",
                Sequence = sequence,
                Data = data
            };
    }

    /// <summary>
    /// Regression test for the E2E suite hang: subscribing with <c>afterSequence</c> at or past a run's
    /// own terminal event must return immediately â€” no future event is ever coming for a
    /// finished run. Before the fix, the replay loop's <c>afterSequence</c> filter excluded
    /// the already-known terminal event, so execution fell through to the live channel wait
    /// and blocked forever (bounded here by the test's own cancellation token, which is what
    /// would have made this test hang instead of fail, before the fix existed).
    /// </summary>
    [Fact]
    public async Task SubscribeAsync_AfterSequenceAtTheRunsTerminalEvent_ReturnsImmediatelyInsteadOfHanging()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var runId = AgentRunId.Create();

        await eventBus.PublishAsync(Event(AgentRunEventType.RunStarted, 1), cancellationToken);
        await eventBus.PublishAsync(Event(AgentRunEventType.RunCompleted, 2), cancellationToken);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var replayed = await eventBus
            .SubscribeAsync(runId, afterSequence: 2, linkedCts.Token)
            .ToListAsync(linkedCts.Token);

        Assert.Empty(replayed);

        AgentRunEvent Event(AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }

    [Theory]
    [InlineData(AgentRunEventType.BudgetExceeded)]
    [InlineData(AgentRunEventType.ContextLimitExceeded)]
    public async Task SubscribeAsync_AfterSequenceAtTerminalFailure_ReturnsImmediatelyInsteadOfHanging(
        AgentRunEventType terminalEventType)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var runId = AgentRunId.Create();

        await eventBus.PublishAsync(Event(AgentRunEventType.RunStarted, 1), cancellationToken);
        await eventBus.PublishAsync(Event(terminalEventType, 2), cancellationToken);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var replayed = await eventBus
            .SubscribeAsync(runId, afterSequence: 2, linkedCts.Token)
            .ToListAsync(linkedCts.Token);

        Assert.Empty(replayed);

        AgentRunEvent Event(AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }

    [Fact]
    public async Task SubscribeAsync_DoesNotDropALowerSequenceThatArrivesAfterAHigherLiveEvent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var runId = AgentRunId.Create();
        await using var live = eventBus
            .SubscribeAsync(runId, cancellationToken: cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        var firstMove = live.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(AgentRunEventType.OutputDeltaProduced, 2), cancellationToken);
        Assert.True(await firstMove);
        Assert.Equal(2, live.Current.Sequence);

        var secondMove = live.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(AgentRunEventType.OutputDeltaProduced, 1), cancellationToken);
        Assert.True(await secondMove);
        Assert.Equal(1, live.Current.Sequence);

        AgentRunEvent Event(AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }

    [Fact]
    public async Task SubscribeAsync_AllRunsFeedStaysLiveAfterAnIndividualRunTerminates()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var firstRun = AgentRunId.Create();
        var secondRun = AgentRunId.Create();

        await using var allRuns = eventBus
            .SubscribeAsync(AgentRunId.Empty, cancellationToken: cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        var firstEvent = allRuns.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(firstRun, AgentRunEventType.RunStarted, 1), cancellationToken);
        Assert.True(await firstEvent);
        Assert.Equal(firstRun, allRuns.Current.RunId);

        var terminalEvent = allRuns.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(firstRun, AgentRunEventType.RunCompleted, 2), cancellationToken);
        Assert.True(await terminalEvent);
        Assert.Equal(AgentRunEventType.RunCompleted, allRuns.Current.Type);

        // A global infrastructure observer must not stop just because one
        // independent run reached a terminal state.
        var laterEvent = allRuns.MoveNextAsync().AsTask();
        await eventBus.PublishAsync(Event(secondRun, AgentRunEventType.OutputDeltaProduced, 1), cancellationToken);
        Assert.True(await laterEvent);
        Assert.Equal(secondRun, allRuns.Current.RunId);

        AgentRunEvent Event(AgentRunId forRunId, AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = forRunId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }

    [Fact]
    public async Task GetLastSequenceAsync_ReturnsHighestPublishedSequenceForThatRunOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventBus = new InMemoryRunEventBus();
        var runId = AgentRunId.Create();
        var otherRunId = AgentRunId.Create();

        Assert.Equal(0, await eventBus.GetLastSequenceAsync(runId, cancellationToken));

        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), cancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 3), cancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2), cancellationToken);
        await eventBus.PublishAsync(Event(otherRunId, AgentRunEventType.RunStarted, 99), cancellationToken);

        Assert.Equal(3, await eventBus.GetLastSequenceAsync(runId, cancellationToken));
        Assert.Equal(99, await eventBus.GetLastSequenceAsync(otherRunId, cancellationToken));

        AgentRunEvent Event(AgentRunId forRunId, AgentRunEventType type, long sequence)
            => new(type, type.ToString(), DateTimeOffset.UtcNow)
            {
                RunId = forRunId,
                TenantId = "tenant-1",
                Sequence = sequence
            };
    }
}
