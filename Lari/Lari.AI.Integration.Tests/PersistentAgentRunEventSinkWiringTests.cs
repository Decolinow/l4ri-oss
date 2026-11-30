using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Data.Streaming;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Integration.Tests;

/// <summary>
/// Proves an AgentRunEvent published to IRunEventBus actually reaches
/// IAgentRunEventStore end-to-end through the existing
/// ILariEventSink/LariEventStreamingObserver/DefaultEventRouter pipeline
///
/// -- not via any direct coupling between the runtime and the store.
/// </summary>
public sealed class PersistentAgentRunEventSinkWiringTests
{
    [Fact]
    public async Task PublishedEvent_ReachesTheDurableStore_ViaTheStreamingObserver()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        services.AddSingleton<IAgentRunEventStore, InMemoryAgentRunEventStore>();
        services.AddLariPersistentRunEventHistoryStreaming();

        using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IRunEventBus>();
        var store = provider.GetRequiredService<IAgentRunEventStore>();
        var hostedService = Assert.Single(provider.GetServices<IHostedService>());
        await hostedService.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var runId = AgentRunId.Create();
            var published = new AgentRunEvent(AgentRunEventType.RunStarted, "hello", DateTimeOffset.UtcNow)
            {
                RunId = runId,
                TenantId = "tenant-a",
                Sequence = 1
            };
            await bus.PublishAsync(published, TestContext.Current.CancellationToken);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            IReadOnlyList<AgentRunEvent> stored = [];
            while (DateTime.UtcNow < deadline)
            {
                stored = await store.GetByRunAsync(runId, cancellationToken: TestContext.Current.CancellationToken);
                if (stored.Count > 0) break;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            var found = Assert.Single(stored);
            Assert.Equal("hello", found.Message);
        }
        finally
        {
            await hostedService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void PersistentHistoryComposition_IsIdempotent()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRunEventBus, InMemoryRunEventBus>();
        services.AddSingleton<IAgentRunEventStore, InMemoryAgentRunEventStore>();
        services.AddLariPersistentRunEventHistoryStreaming();
        services.AddLariPersistentRunEventHistoryStreaming();

        using var provider = services.BuildServiceProvider();

        Assert.Single(provider.GetServices<ILariEventSink>());
        Assert.Single(provider.GetServices<IHostedService>());
        var route = Assert.Single(provider.GetRequiredService<IOptions<StreamingOptions>>().Value.Routes);
        Assert.Equal(PersistentAgentRunEventSink.SinkName, route.SinkName);
        Assert.Empty(route.IncludedEventTypes);
    }

    [Fact]
    public void Router_HasAnEmptyDefaultRouteList_UntilExplicitlyConfigured()
    {
        // The low-level options type starts empty. The persistent-history
        // helper adds the core route; optional sink routes remain explicit.
        var options = new StreamingOptions();
        Assert.Empty(options.Routes);
    }
}
