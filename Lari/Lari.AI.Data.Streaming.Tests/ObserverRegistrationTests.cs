using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Data.Streaming.Tests;

public sealed class ObserverRegistrationTests
{
    private const string HostedServiceName = "LariEventStreamingHostedService";

    private static int ObserverHostCount(IServiceCollection services)
        => services.Count(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType?.Name == HostedServiceName);

    [Fact]
    public void AddLariEventStreamingObserverHost_RegistersTheObserverAndExactlyOneHostedService()
    {
        var services = new ServiceCollection();

        services.AddLariEventStreamingObserverHost();

        Assert.Equal(1, ObserverHostCount(services));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(LariEventStreamingObserver));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ILariEventRouter));
    }

    [Fact]
    public void AddLariEventStreamingObserverHost_CalledRepeatedly_StaysIdempotent()
    {
        var services = new ServiceCollection();

        services.AddLariEventStreamingObserverHost();
        services.AddLariEventStreamingObserverHost();

        Assert.Equal(1, ObserverHostCount(services));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(LariEventStreamingObserver));
    }

    [Fact]
    public void AddLariEventStreamingObserverHost_CombinedWithPersistentHistory_StaysSingleInEitherOrder()
    {
        var hostFirst = new ServiceCollection();
        hostFirst.AddLariEventStreamingObserverHost();
        hostFirst.AddLariPersistentRunEventHistoryStreaming();

        var historyFirst = new ServiceCollection();
        historyFirst.AddLariPersistentRunEventHistoryStreaming();
        historyFirst.AddLariEventStreamingObserverHost();

        Assert.Equal(1, ObserverHostCount(hostFirst));
        Assert.Equal(1, ObserverHostCount(historyFirst));
    }

    [Fact]
    public async Task TheObserverDoesNotStartOnABusWhoseFeedIsOff()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Lari.AI.Core.Runs.Ports.IRunEventBus>(new FeedOffBus());
        services.AddLariEventStreamingObserverHost();
        await using var provider = services.BuildServiceProvider();
        var observer = provider.GetRequiredService<LariEventStreamingObserver>();

        var error = Assert.Throws<InvalidOperationException>(() => observer.Start());

        Assert.Contains("FeedEnabled", error.Message, StringComparison.Ordinal);
    }

    private sealed class FeedOffBus : Lari.AI.Core.Runs.Ports.IRunEventBus, Lari.AI.Core.Runs.Ports.IRunEventFeed
    {
        public int PartitionCount => 1;

        public bool IsAvailable => false;

        public ValueTask PublishAsync(Lari.AI.Core.Runs.Domain.AgentRunEvent @event, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public IAsyncEnumerable<Lari.AI.Core.Runs.Domain.AgentRunEvent> SubscribeAsync(
            Lari.AI.Core.Runs.Domain.AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<long> GetLastSequenceAsync(Lari.AI.Core.Runs.Domain.AgentRunId runId, CancellationToken cancellationToken)
            => ValueTask.FromResult(0L);

        public IAsyncEnumerable<Lari.AI.Core.Runs.Ports.RunEventDelivery> ConsumePartitionAsync(
            int partition, string consumer, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public void AddLariPersistentRunEventHistoryStreaming_KeepsRegisteringTheHostedService()
    {
        var services = new ServiceCollection();

        services.AddLariPersistentRunEventHistoryStreaming();

        Assert.Equal(1, ObserverHostCount(services));
    }

    [Fact]
    public void AddLariEventStreaming_AloneRegistersNoHostedService()
    {
        var services = new ServiceCollection();

        services.AddLariEventStreaming();

        Assert.Equal(0, ObserverHostCount(services));
    }
}
