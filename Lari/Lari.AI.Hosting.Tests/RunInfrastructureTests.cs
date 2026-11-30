using Lari.AI.Hosting;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary><c>Lari:Runs:*</c>: which run event bus, orchestrator and event sequence allocator the host registers.</summary>
public sealed class RunInfrastructureTests
{
    private const string Redis = "redis.invalid:6379,abortConnect=false";

    private static IConfiguration Config(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)).Build();

    private static Type OrchestratorImplementation(IServiceCollection services)
        => services.Last(descriptor => descriptor.ServiceType == typeof(IAgentRunOrchestrator)).ImplementationType!;

    [Fact]
    public void NothingConfigured_IsTheInMemoryBusAndTheSingleNodeOrchestrator()
    {
        var services = new ServiceCollection();

        var selection = services.AddLariApiRunInfrastructure(Config(), CoreApiPersistence.InMemory);

        Assert.Equal("memory", selection.EventBus);
        Assert.Equal("single-node", selection.Orchestration);
        Assert.Equal("local", selection.SequenceAllocator);
        Assert.Equal(typeof(InMemoryRunEventBus), services.Last(d => d.ServiceType == typeof(IRunEventBus)).ImplementationType);
        Assert.Equal(typeof(SingleNodeAgentRunOrchestrator), OrchestratorImplementation(services));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IRunEventSequenceAllocator));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IRunEventFeed));
    }

    [Fact]
    public void RedisConfiguredButNotSelected_KeepsTheInMemoryDefaults()
    {
        var services = new ServiceCollection();

        var selection = services.AddLariApiRunInfrastructure(Config(("ConnectionStrings:Redis", Redis)), CoreApiPersistence.Mongo);

        Assert.Equal("memory", selection.EventBus);
        Assert.Equal("single-node", selection.Orchestration);
        Assert.Equal(typeof(SingleNodeAgentRunOrchestrator), OrchestratorImplementation(services));
    }

    [Fact]
    public void EventBusRedisWithoutConnectionString_FailsNamingBothKeys()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRunInfrastructure(Config(("Lari:Runs:EventBus", "redis")), CoreApiPersistence.Mongo));

        Assert.Contains("Lari:Runs:EventBus", error.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OrchestrationDistributedWithoutRedis_Fails()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRunInfrastructure(Config(("Lari:Runs:Orchestration", "distributed")), CoreApiPersistence.Mongo));

        Assert.Contains("Lari:Runs:Orchestration", error.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OrchestrationDistributedWithTheMemoryProvider_Fails()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRunInfrastructure(
                Config(("Lari:Runs:Orchestration", "distributed"), ("ConnectionStrings:Redis", Redis)), CoreApiPersistence.InMemory));

        Assert.Contains("Lari:Runs:Orchestration", error.Message, StringComparison.Ordinal);
        Assert.Contains("mongodb or postgresql", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SequenceAllocatorRedisWithoutConnectionString_Fails()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRunInfrastructure(Config(("Lari:Runs:SequenceAllocator", "redis")), CoreApiPersistence.Mongo));

        Assert.Contains("Lari:Runs:SequenceAllocator", error.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lari:Runs:EventBus", "kafka")]
    [InlineData("Lari:Runs:Orchestration", "cluster")]
    [InlineData("Lari:Runs:SequenceAllocator", "database")]
    public void AnUnknownValue_FailsNamingTheKeyAndTheAllowedValues(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiRunInfrastructure(Config((key, value)), CoreApiPersistence.Mongo));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.Contains("Allowed values", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiReplicaDefaultsToRedisBusAndDistributedOrchestration()
    {
        var services = new ServiceCollection();

        var selection = services.AddLariApiRunInfrastructure(
            Config(("Lari:Deployment:MultiReplica", "true"), ("ConnectionStrings:Redis", Redis)), CoreApiPersistence.Mongo);

        Assert.Equal("redis", selection.EventBus);
        Assert.Equal("distributed", selection.Orchestration);
        Assert.Equal("redis", selection.SequenceAllocator);
        Assert.Equal(typeof(DistributedAgentRunOrchestrator), OrchestratorImplementation(services));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IAgentRunOrchestrator) && d.ImplementationType == typeof(SingleNodeAgentRunOrchestrator));
        using var provider = services.BuildServiceProvider();
        Assert.IsType<RedisRunEventBus>(provider.GetRequiredService<IRunEventBus>());
        Assert.IsType<RedisRunEventBus>(provider.GetRequiredService<IRunEventFeed>());
        Assert.IsType<RedisRunEventSequenceAllocator>(provider.GetRequiredService<IRunEventSequenceAllocator>());
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IRunEventBus) && d.ImplementationType == typeof(InMemoryRunEventBus));
    }

    [Fact]
    public void MultiReplicaWithPostgres_AlsoDistributes()
    {
        var selection = new ServiceCollection().AddLariApiRunInfrastructure(
            Config(("Lari:Deployment:MultiReplica", "true"), ("ConnectionStrings:Redis", Redis)), CoreApiPersistence.PostgreSql);

        Assert.True(selection.UsesDistributedOrchestration);
    }

    [Fact]
    public void ExplicitRedisBusWithoutMultiReplica_RegistersTheBusAndTheAllocatorButKeepsTheSingleNodeOrchestrator()
    {
        var services = new ServiceCollection();

        var selection = services.AddLariApiRunInfrastructure(
            Config(("Lari:Runs:EventBus", "redis"), ("ConnectionStrings:Redis", Redis)), CoreApiPersistence.InMemory);

        Assert.Equal("redis", selection.EventBus);
        Assert.Equal("single-node", selection.Orchestration);
        Assert.Equal("redis", selection.SequenceAllocator);
        Assert.Equal(typeof(SingleNodeAgentRunOrchestrator), OrchestratorImplementation(services));
    }

    [Fact]
    public void SequenceAllocatorLocal_KeepsTheProcessLocalCounterWithTheRedisBus()
    {
        var services = new ServiceCollection();

        var selection = services.AddLariApiRunInfrastructure(
            Config(("Lari:Runs:EventBus", "redis"), ("Lari:Runs:SequenceAllocator", "local"), ("ConnectionStrings:Redis", Redis)),
            CoreApiPersistence.Mongo);

        Assert.Equal("local", selection.SequenceAllocator);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IRunEventSequenceAllocator));
    }

    [Fact]
    public void BusOptionsComeFromTheRedisEventBusSection()
    {
        var services = new ServiceCollection();
        services.AddLariApiRunInfrastructure(
            Config(("Lari:Runs:EventBus", "redis"), ("ConnectionStrings:Redis", Redis), ("Lari:Redis:EventBus:FeedPartitions", "8")),
            CoreApiPersistence.Mongo);

        using var provider = services.BuildServiceProvider();

        Assert.Equal(8, provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RedisEventBusOptions>>().Value.FeedPartitions);
    }
}
