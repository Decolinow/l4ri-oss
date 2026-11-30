using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Vector;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Memory.Retention;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class MemoryRuntimeServiceExtensionsTests
{
    [Fact]
    public void RegistersMemoryServicesAndIsIdempotent()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryRuntimeServices();
        services.AddLariMemoryRuntimeServices();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryService));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(MemoryRetentionSweepService));
        Assert.Equal(5, services.Count(descriptor => descriptor.ServiceType == typeof(IMemoryResultRanker)));
        foreach (var strategy in Enum.GetValues<Lari.AI.Core.Memory.Domain.MemoryRankingStrategyKind>())
        {
            Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IMemoryResultRanker) && descriptor.ImplementationType is { } type && ((IMemoryResultRanker)Activator.CreateInstance(type)!).Strategy == strategy);
        }
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryConfigResolver));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryContextInjector));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryRerankerProvider));
    }

    [Fact]
    public void RegistersTheVectorStoresAsInMemoryDefaults_AndTheQueueIsTheJobStore()
    {
        var services = new ServiceCollection();

        services.AddLariMemoryRuntimeServices();
        services.AddLariMemoryRuntimeServices();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemoryMemoryVectorJobStore>(provider.GetRequiredService<IMemoryVectorJobStore>());
        Assert.Same(provider.GetRequiredService<IMemoryVectorJobStore>(), provider.GetRequiredService<IMemoryVectorJobQueue>());
        Assert.IsType<InMemoryMemoryEmbeddingStateStore>(provider.GetRequiredService<IMemoryEmbeddingStateStore>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryVectorJobStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryEmbeddingStateStore));
    }

    [Fact]
    public void KeepsAHostVectorJobStore()
    {
        var hostStore = Mock.Of<IMemoryVectorJobStore>();
        var services = new ServiceCollection();
        services.AddSingleton(hostStore);

        services.AddLariMemoryRuntimeServices();

        using var provider = services.BuildServiceProvider();
        Assert.Same(hostStore, provider.GetRequiredService<IMemoryVectorJobStore>());
        Assert.Same(hostStore, provider.GetRequiredService<IMemoryVectorJobQueue>());
    }

    [Fact]
    public void PreservesHostMemoryServiceAndOnlyAddsEntityExtractionWhenEnabled()
    {
        var hostMemoryService = Mock.Of<IMemoryService>();
        var services = new ServiceCollection();
        services.AddSingleton<IMemoryService>(hostMemoryService);

        services.AddLariMemoryRuntimeServices();
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IEntityExtractor));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryService));

        services.AddLariMemoryRuntimeServices(enableEntityExtraction: true);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEntityExtractor));
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(IMemoryResultRanker)
            && descriptor.ImplementationType == typeof(GraphBoostedMemoryRanker));
        Assert.Same(hostMemoryService, services.Single(descriptor =>
            descriptor.ServiceType == typeof(IMemoryService)).ImplementationInstance);
    }
}
