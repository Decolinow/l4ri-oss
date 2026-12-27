using System.Diagnostics.Metrics;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Redis memory at the high watermark: the bus stops writing the token deltas of a run to its live tail, but a subscriber still gets
/// the run's other events up to its final one, and the global feed (the source of the durable history) keeps every event, deltas
/// included. Needs Docker or a reachable Redis; skipped otherwise.
/// </summary>
public sealed class RedisBusSheddingTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;

    public async ValueTask InitializeAsync() => _redis = await IntegrationInfrastructure.TryConnectRedisAsync();

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedPressure(bool above) : IRedisMemoryPressure
    {
        public bool IsAboveHighWatermark => above;
    }

    private static AgentRunEvent Event(AgentRunId runId, AgentRunEventType type, long sequence, object? data = null)
        => new(type, "payload", DateTimeOffset.UtcNow) { RunId = runId, Sequence = sequence, Data = data };

    [Fact]
    public async Task RunAboveTheWatermark_StillDeliversItsFinalMessageAndWritesTheWholeHistory()
    {
        if (_redis is null)
        {
            Assert.Skip("Redis is not reachable.");
        }

        var options = new RedisEventBusOptions { FeedGroup = "it-" + Guid.NewGuid().ToString("N")[..12], FeedPartitions = 2 };
        var bus = new RedisRunEventBus(_redis, Options.Create(options), new FixedPressure(above: true));
        var runId = AgentRunId.Create();
        long shedCount = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == RedisDiagnostics.MeterName && instrument.Name == "lari.redis.bus.shed")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => Interlocked.Add(ref shedCount, measurement));
        listener.Start();

        var delivered = new List<AgentRunEvent>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(30));
        var subscriber = Task.Run(async () =>
        {
            await foreach (var evt in bus.SubscribeAsync(runId, cancellationToken: window.Token))
            {
                lock (delivered)
                {
                    delivered.Add(evt);
                }

                if (evt.Type == AgentRunEventType.RunCompleted)
                {
                    return;
                }
            }
        }, window.Token);

        await bus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), Ct);
        await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 2, "Hel"), Ct);
        await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 3, "lo"), Ct);
        await bus.PublishAsync(Event(runId, AgentRunEventType.ReasoningDeltaProduced, 4, "thinking"), Ct);
        await bus.PublishAsync(Event(runId, AgentRunEventType.ToolCallCompleted, 5), Ct);
        await bus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 6, new { output = "Hello" }), Ct);

        await subscriber.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // The live tail: everything but the deltas, ending with the final event that carries the message, and a signal that events
        // were dropped (the highest dropped sequence is the last delta, 4), so the subscriber reloads them from the durable history.
        lock (delivered)
        {
            Assert.Equal([1L, 5L, 6L], delivered.Where(e => e.Type != AgentRunEventType.HistoryReloadRequired).Select(e => e.Sequence).ToArray());
            Assert.Equal(AgentRunEventType.RunCompleted, delivered[^1].Type);
            var signals = delivered.Where(e => e.Type == AgentRunEventType.HistoryReloadRequired).ToArray();
            Assert.NotEmpty(signals);
            Assert.Equal(4L, signals[^1].Sequence);
        }

        // The feed (what the durable history is written from): every event, the deltas too, in order.
        var partition = RedisRunEventBus.PartitionOf(runId, options.FeedPartitions);
        var history = new List<long>();
        await foreach (var delivery in bus.ConsumePartitionAsync(partition, "shedding-test", window.Token))
        {
            if (delivery.Event.RunId == runId)
            {
                history.Add(delivery.Event.Sequence);
            }

            await delivery.AcknowledgeAsync();
            if (history.Count == 6)
            {
                break;
            }
        }

        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], history);
        Assert.True(Interlocked.Read(ref shedCount) >= 3, "Each shed delta is counted in lari.redis.bus.shed.");
    }

    [Fact]
    public async Task RunBelowTheWatermark_DeliversTheDeltasToTheLiveTail()
    {
        if (_redis is null)
        {
            Assert.Skip("Redis is not reachable.");
        }

        var bus = new RedisRunEventBus(
            _redis,
            Options.Create(new RedisEventBusOptions { FeedGroup = "it-" + Guid.NewGuid().ToString("N")[..12] }),
            new FixedPressure(above: false));
        var runId = AgentRunId.Create();
        await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 1, "a"), Ct);
        await bus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 2), Ct);

        var sequences = new List<long>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        window.CancelAfter(TimeSpan.FromSeconds(20));
        await foreach (var evt in bus.SubscribeAsync(runId, cancellationToken: window.Token))
        {
            sequences.Add(evt.Sequence);
        }

        Assert.Equal([1L, 2L], sequences);
    }
}
