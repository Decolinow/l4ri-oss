using Lari.AI.Core.Runs.Domain;
using Lari.AI.Distribution.Redis.Runs;
using StackExchange.Redis;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="RedisRunEventBus"/> against the real k3d Redis
/// instance: publish/replay ordering and <c>GetLastSequenceAsync</c> depend on
/// Redis Streams behavior (XADD/XREAD/XREVRANGE) that a mock cannot verify.
/// </summary>
public sealed class RedisRunEventBusTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;
    private RedisRunEventBus? _eventBus;
    private readonly List<AgentRunId> _createdRuns = [];

    public async ValueTask InitializeAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        if (_redis is not null)
        {
            _eventBus = new RedisRunEventBus(_redis);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            var db = _redis.GetDatabase();
            foreach (var runId in _createdRuns)
            {
                await db.KeyDeleteAsync($"lari:run:events:{runId}");
            }

            await _redis.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishScript_WritesTheFeedOnlyWhenItIsEnabled(bool feedEnabled)
    {
        RequireEventBus();
        var eventBus = new RedisRunEventBus(_redis!, Microsoft.Extensions.Options.Options.Create(new RedisEventBusOptions { FeedEnabled = feedEnabled }));
        var ct = TestContext.Current.CancellationToken;
        var runId = NewRunId();

        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), ct);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 2), ct);

        var db = _redis!.GetDatabase();
        var feed = await db.StreamRangeAsync(
            $"lari:run:events:feed:{RedisRunEventBus.PartitionOf(runId, eventBus.PartitionCount)}");
        var inFeed = feed.Count(entry => ((string)entry["json"]!).Contains(runId.Value.ToString(), StringComparison.Ordinal));
        Assert.Equal(feedEnabled ? 2 : 0, inFeed);
        // The live tail has both events either way.
        Assert.Equal(2, await db.StreamLengthAsync($"lari:run:events:{runId}"));
    }

    [Fact]
    public async Task PublishAsync_ThenSubscribeAsync_ReplaysPublishedEventsInOrder()
    {
        var eventBus = RequireEventBus();
        var runId = NewRunId();

        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 3), TestContext.Current.CancellationToken);

        var replayed = new List<AgentRunEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var evt in eventBus.SubscribeAsync(runId, afterSequence: null, cts.Token))
        {
            replayed.Add(evt);
        }

        Assert.Equal([1L, 2L, 3L], replayed.Select(e => e.Sequence));
        Assert.Equal(AgentRunEventType.RunCompleted, replayed[^1].Type);
    }

    [Fact]
    public async Task SubscribeAsync_WithAfterSequence_OnlyReplaysNewerEvents()
    {
        var eventBus = RequireEventBus();
        var runId = NewRunId();
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 3), TestContext.Current.CancellationToken);

        var replayed = new List<AgentRunEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var evt in eventBus.SubscribeAsync(runId, afterSequence: 1, cts.Token))
        {
            replayed.Add(evt);
        }

        Assert.Equal([2L, 3L], replayed.Select(e => e.Sequence));
    }

    /// <summary>
    /// Regression test for the E2E suite hang: subscribing with <c>afterSequence</c> at or past a run's
    /// own terminal event must return immediately, not poll forever. Bounded by a short
    /// timeout so a regression here fails the test instead of hanging the whole suite again.
    /// </summary>
    [Fact]
    public async Task SubscribeAsync_AfterSequenceAtTheRunsTerminalEvent_ReturnsImmediatelyInsteadOfHanging()
    {
        var eventBus = RequireEventBus();
        var runId = NewRunId();
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 2), TestContext.Current.CancellationToken);

        var replayed = new List<AgentRunEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var evt in eventBus.SubscribeAsync(runId, afterSequence: 2, cts.Token))
        {
            replayed.Add(evt);
        }

        Assert.Empty(replayed);
    }

    [Fact]
    public async Task SubscribeAsync_RoundTripsReasoningDeltaTextThroughTheJsonStreamEncoding()
    {
        var eventBus = RequireEventBus();
        var runId = NewRunId();

        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(
            Event(runId, AgentRunEventType.ReasoningDeltaProduced, 2) with { Data = "Weighing the options." },
            TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 3), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 4), TestContext.Current.CancellationToken);

        var replayed = new List<AgentRunEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var evt in eventBus.SubscribeAsync(runId, afterSequence: null, cts.Token))
        {
            replayed.Add(evt);
        }

        var reasoningEvent = Assert.Single(replayed, e => e.Type == AgentRunEventType.ReasoningDeltaProduced);
        // Data round-trips through Redis as JSON, so it comes back as a
        // JsonElement rather than the original CLR string (unlike the
        // in-memory bus, which never serializes) — this is pre-existing
        // behavior shared by every string-typed Data payload (e.g.
        // OutputDeltaProduced), not specific to reasoning deltas.
        var dataElement = Assert.IsType<JsonElement>(reasoningEvent.Data);
        Assert.Equal("Weighing the options.", dataElement.GetString());
    }

    [Fact]
    public async Task GetLastSequenceAsync_ReturnsHighestPublishedSequence()
    {
        var eventBus = RequireEventBus();
        var runId = NewRunId();

        Assert.Equal(0, await eventBus.GetLastSequenceAsync(runId, cancellationToken: TestContext.Current.CancellationToken));

        await eventBus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), TestContext.Current.CancellationToken);
        await eventBus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 5), TestContext.Current.CancellationToken);

        Assert.Equal(5, await eventBus.GetLastSequenceAsync(runId, cancellationToken: TestContext.Current.CancellationToken));
    }

    private RedisRunEventBus RequireEventBus()
    {
        if (_eventBus is null)
        {
            Assert.Skip($"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} is not reachable.");
        }

        return _eventBus;
    }

    private AgentRunId NewRunId()
    {
        var runId = AgentRunId.Create();
        _createdRuns.Add(runId);
        return runId;
    }

    private static AgentRunEvent Event(AgentRunId runId, AgentRunEventType type, long sequence)
        => new(type, type.ToString(), DateTimeOffset.UtcNow)
        {
            RunId = runId,
            TenantId = "tenant-it",
            Sequence = sequence
        };
}
