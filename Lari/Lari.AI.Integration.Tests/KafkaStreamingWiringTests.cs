using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Data.Streaming;
using Lari.AI.Data.Streaming.Kafka;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Integration.Tests;

/// <summary>
/// Proves
/// <c>Lari.AI.Data.Streaming.Kafka</c> is now actually wired into the
/// solution (previously confirmed unbuilt â€” no project reference existed
/// anywhere) and self-registers correctly, including the
/// <see cref="ModuleDescriptor.RequiredCategory"/> declaration. Doesn't
/// resolve <see cref="ILariEventSink"/> itself â€” building the real
/// <c>Confluent.Kafka</c> producer needs a reachable broker, same "live
/// provider construction is opt-in" reasoning as
/// <c>ProviderPackageWiringTests</c> skips resolving the Google/Amazon
/// clients. Real Kafka delivery, topic mapping, durable history, and host
/// shutdown are covered by <see cref="KafkaEventStreamingIntegrationTests"/>.
/// </summary>
public sealed class KafkaStreamingWiringTests
{
    [Fact]
    public void AddLariKafkaEventSink_RegistersDescriptorWithEventBusRequiredCategory()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        services.AddLariKafkaEventSink(options =>
        {
            options.BootstrapServers = "kafka.invalid:9092";
        });

        using var provider = services.BuildServiceProvider();

        var descriptor = Assert.Single(
            provider.GetServices<ModuleDescriptor>(),
            d => d.Category == ModuleCategory.Streaming);
        Assert.Equal("kafka", descriptor.Name);
        Assert.Equal(ModuleCategory.EventBus, descriptor.RequiredCategory);
        Assert.NotEmpty(descriptor.Parameters);

        var route = Assert.Single(provider.GetRequiredService<IOptions<StreamingOptions>>().Value.Routes);
        Assert.Equal(KafkaEventSink.SinkName, route.SinkName);
        Assert.Empty(route.IncludedEventTypes);

        // ILariEventRouter/LariEventStreamingObserver are safe to resolve â€”
        // they don't touch the network.
        Assert.NotNull(provider.GetRequiredService<ILariEventRouter>());
        Assert.NotNull(provider.GetRequiredService<LariEventStreamingObserver>());
    }

    [Fact]
    public void AddLariKafkaEventSink_PreservesAHostConfiguredKafkaRoute()
    {
        var services = new ServiceCollection();
        services.Configure<StreamingOptions>(options => options.Routes.Add(new SinkRouteOptions
        {
            SinkName = KafkaEventSink.SinkName,
            IncludedEventTypes = ["RunStarted"]
        }));
        services.AddLariKafkaEventSink();

        using var provider = services.BuildServiceProvider();

        var route = Assert.Single(provider.GetRequiredService<IOptions<StreamingOptions>>().Value.Routes);
        Assert.Equal(KafkaEventSink.SinkName, route.SinkName);
        Assert.Equal("RunStarted", Assert.Single(route.IncludedEventTypes));
    }

    [Fact]
    public async Task KafkaModuleRoute_ForwardsEventsToTheSinkUsingItsCanonicalName()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        services.AddLariKafkaEventSink();
        services.RemoveAll<ILariEventSink>();

        var sink = new RecordingSink();
        services.AddSingleton<ILariEventSink>(sink);

        using var provider = services.BuildServiceProvider();

        var @event = new AgentRunEvent(
            AgentRunEventType.RunStarted,
            "route ownership",
            DateTimeOffset.UtcNow)
        {
            RunId = AgentRunId.Create(),
            TenantId = "tenant-a",
            Sequence = 1
        };

        await provider.GetRequiredService<ILariEventRouter>().RouteEventAsync(
            @event,
            TestContext.Current.CancellationToken);

        Assert.Same(@event, Assert.Single(sink.Events));
    }

    [Fact]
    public void AddLariKafkaEventSink_RegistersExactlyOneObserverHostedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        services.AddLariKafkaEventSink();

        using var provider = services.BuildServiceProvider();

        var hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.Equal("LariEventStreamingHostedService", hosted.GetType().Name);
    }

    [Fact]
    public void AddLariKafkaEventSink_WithPersistentHistory_StillYieldsOneHostedServiceAndOneObserver()
    {
        var kafkaFirst = new ServiceCollection();
        kafkaFirst.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        kafkaFirst.AddSingleton<IAgentRunEventStore, InMemoryAgentRunEventStore>();
        kafkaFirst.AddLariKafkaEventSink();
        kafkaFirst.AddLariPersistentRunEventHistoryStreaming();

        var historyFirst = new ServiceCollection();
        historyFirst.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        historyFirst.AddSingleton<IAgentRunEventStore, InMemoryAgentRunEventStore>();
        historyFirst.AddLariPersistentRunEventHistoryStreaming();
        historyFirst.AddLariKafkaEventSink();

        foreach (var services in new[] { kafkaFirst, historyFirst })
        {
            using var provider = services.BuildServiceProvider();
            Assert.Single(provider.GetServices<IHostedService>());
            Assert.Same(
                provider.GetRequiredService<LariEventStreamingObserver>(),
                provider.GetRequiredService<LariEventStreamingObserver>());
            Assert.Single(services, descriptor => descriptor.ServiceType == typeof(LariEventStreamingObserver));
        }
    }

    [Fact]
    public async Task KafkaOnlyHost_DeliversAPublishedEventWithoutAManualObserverStart()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        services.AddLariKafkaEventSink();
        services.RemoveAll<ILariEventSink>();
        var sink = new RecordingSink();
        services.AddSingleton<ILariEventSink>(sink);

        using var provider = services.BuildServiceProvider();
        var hosted = Assert.Single(provider.GetServices<IHostedService>());
        await hosted.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var published = new AgentRunEvent(AgentRunEventType.RunStarted, "kafka only", DateTimeOffset.UtcNow)
            {
                RunId = AgentRunId.Create(),
                TenantId = "tenant-a",
                Sequence = 1
            };
            await provider.GetRequiredService<IRunEventBus>()
                .PublishAsync(published, TestContext.Current.CancellationToken);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && sink.Events.Count == 0)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.Equal("kafka only", Assert.Single(sink.Events).Message);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    private sealed class RecordingSink : ILariEventSink
    {
        public string Name => KafkaEventSink.SinkName;

        public List<AgentRunEvent> Events { get; } = [];

        public ValueTask WriteAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            Events.Add(@event);
            return ValueTask.CompletedTask;
        }
    }
}
