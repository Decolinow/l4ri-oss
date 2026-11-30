using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.DependencyInjection;

public sealed class DistributedRunOrchestrationExtensionsTests
{
    [Fact]
    public void RegistersDistributedOrchestratorAndRecoveryServiceOnce()
    {
        var services = new ServiceCollection();

        services.AddLariDistributedRunOrchestration();
        services.AddLariDistributedRunOrchestration();

        var orchestrator = Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IAgentRunOrchestrator));
        Assert.Equal(typeof(DistributedAgentRunOrchestrator), orchestrator.ImplementationType);
        Assert.Single(services,
            descriptor => descriptor.ImplementationType == typeof(AbandonedRunRecoveryService));
    }

    [Fact]
    public void RegistersTheContinuationDispatcherOnce()
    {
        var services = new ServiceCollection();

        services.AddLariDistributedRunOrchestration();
        services.AddLariDistributedRunOrchestration();

        var registration = Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IRunContinuationDispatcher));
        Assert.Equal(typeof(OrchestratorRunContinuationDispatcher), registration.ImplementationType);
    }

    [Fact]
    public void PreservesAHostProvidedOrchestrator()
    {
        var hostOrchestrator = Mock.Of<IAgentRunOrchestrator>();
        var services = new ServiceCollection();
        services.AddSingleton(hostOrchestrator);

        services.AddLariDistributedRunOrchestration();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAgentRunOrchestrator));
        using var provider = services.BuildServiceProvider();
        Assert.Same(hostOrchestrator, provider.GetRequiredService<IAgentRunOrchestrator>());
    }
}
