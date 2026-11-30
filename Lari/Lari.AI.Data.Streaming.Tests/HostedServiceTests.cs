using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Data.Streaming.Tests;

public sealed class HostedServiceTests
{
    [Fact]
    public async Task StartAsync_WithObserverDisabled_RoutesNoEvent()
    {
        var bus = new BroadcastBus();
        var sink = new RecordingSink();
        await using var provider = BuildProvider(bus, sink, observerEnabled: false);
        var hosted = Assert.Single(provider.GetServices<IHostedService>());

        await hosted.StartAsync(TestContext.Current.CancellationToken);
        await bus.PublishAsync(CreateEvent(), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await hosted.StopAsync(TestContext.Current.CancellationToken);

        Assert.Empty(sink.Events);
        Assert.Equal(0, bus.TotalSubscriptions);
    }

    [Fact]
    public async Task StartAsync_ByDefault_RoutesPublishedEvents()
    {
        var bus = new BroadcastBus();
        var sink = new RecordingSink();
        await using var provider = BuildProvider(bus, sink, observerEnabled: null);
        var hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.True(provider.GetRequiredService<IOptions<StreamingOptions>>().Value.ObserverEnabled);

        await hosted.StartAsync(TestContext.Current.CancellationToken);
        await bus.WaitForSubscribersAsync(1, TestContext.Current.CancellationToken);
        var runEvent = CreateEvent();
        await bus.PublishAsync(runEvent, TestContext.Current.CancellationToken);
        await sink.WaitForCountAsync(1, TestContext.Current.CancellationToken);
        await hosted.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal([runEvent.EventId], sink.Events.Select(e => e.EventId).ToArray());
    }

    [Fact]
    public async Task TwoReplicasOnOneBus_OnlyTheEnabledOneWritesToItsSink()
    {
        var bus = new BroadcastBus();
        var forwarderSink = new RecordingSink();
        var passiveSink = new RecordingSink();
        await using var forwarder = BuildProvider(bus, forwarderSink, observerEnabled: true);
        await using var passive = BuildProvider(bus, passiveSink, observerEnabled: false);
        var forwarderHost = Assert.Single(forwarder.GetServices<IHostedService>());
        var passiveHost = Assert.Single(passive.GetServices<IHostedService>());

        await forwarderHost.StartAsync(TestContext.Current.CancellationToken);
        await passiveHost.StartAsync(TestContext.Current.CancellationToken);
        await bus.WaitForSubscribersAsync(1, TestContext.Current.CancellationToken);
        var events = Enumerable.Range(1, 3).Select(i => CreateEvent(i)).ToArray();
        foreach (var runEvent in events)
        {
            await bus.PublishAsync(runEvent, TestContext.Current.CancellationToken);
        }

        await forwarderSink.WaitForCountAsync(events.Length, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await forwarderHost.StopAsync(TestContext.Current.CancellationToken);
        await passiveHost.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(events.Select(e => e.EventId).ToArray(), forwarderSink.Events.Select(e => e.EventId).ToArray());
        Assert.Empty(passiveSink.Events);
        Assert.Equal(1, bus.TotalSubscriptions);
    }

    private static ServiceProvider BuildProvider(BroadcastBus bus, RecordingSink sink, bool? observerEnabled)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus>(bus);
        services.AddSingleton<ILariEventSink>(sink);
        services.AddLariEventStreamingObserverHost();
        services.Configure<StreamingOptions>(options =>
        {
            options.Routes.Add(new SinkRouteOptions { SinkName = sink.Name });
            if (observerEnabled is { } value)
            {
                options.ObserverEnabled = value;
            }
        });
        return services.BuildServiceProvider();
    }

    private static AgentRunEvent CreateEvent(long sequence = 1)
        => new(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow)
        {
            RunId = AgentRunId.Create(),
            TenantId = "tenant-a",
            Sequence = sequence,
        };

    private sealed class RecordingSink : ILariEventSink
    {
        private readonly ConcurrentQueue<AgentRunEvent> _events = new();
        public string Name => "recording";
        public IReadOnlyCollection<AgentRunEvent> Events => _events.ToArray();

        public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            _events.Enqueue(@event);
            return ValueTask.CompletedTask;
        }

        public async Task WaitForCountAsync(int count, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (_events.Count < count && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }

            Assert.True(_events.Count >= count, "The sink did not receive the expected events in time.");
        }
    }

    /// <summary>A shared bus: every subscriber of the all-runs stream receives every published event.</summary>
    private sealed class BroadcastBus : IRunEventBus
    {
        private readonly object _gate = new();
        private readonly List<Channel<AgentRunEvent>> _subscribers = [];
        private int _total;

        public int SubscriberCount
        {
            get
            {
                lock (_gate)
                {
                    return _subscribers.Count;
                }
            }
        }

        public int TotalSubscriptions => Volatile.Read(ref _total);

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(runEvent);
                }
            }

            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
            AgentRunId runId,
            long? afterSequence = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var channel = Channel.CreateUnbounded<AgentRunEvent>();
            lock (_gate)
            {
                _subscribers.Add(channel);
                _total++;
            }

            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return item;
                }
            }
            finally
            {
                lock (_gate)
                {
                    _subscribers.Remove(channel);
                }
            }
        }

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0L);

        public async Task WaitForSubscribersAsync(int count, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (SubscriberCount < count && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }

            Assert.True(SubscriberCount >= count, "The observer did not subscribe in time.");
        }
    }
}
