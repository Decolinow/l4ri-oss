using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.DependencyInjection;

public sealed class SingleNodeRunOrchestratorExtensionsTests
{
    [Fact]
    public void RegistersTheSingleNodeOrchestratorOnce()
    {
        var services = new ServiceCollection();

        services.AddLariSingleNodeRunOrchestrator();
        services.AddLariSingleNodeRunOrchestrator();

        var registration = Assert.Single(services,
            descriptor => descriptor.ServiceType == typeof(IAgentRunOrchestrator));
        Assert.Equal(typeof(SingleNodeAgentRunOrchestrator), registration.ImplementationType);
    }

    [Fact]
    public void RegistersTheContinuationDispatcherOnce()
    {
        var services = new ServiceCollection();

        services.AddLariSingleNodeRunOrchestrator();
        services.AddLariSingleNodeRunOrchestrator();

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

        services.AddLariSingleNodeRunOrchestrator();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAgentRunOrchestrator));
        using var provider = services.BuildServiceProvider();
        Assert.Same(hostOrchestrator, provider.GetRequiredService<IAgentRunOrchestrator>());
    }
}
