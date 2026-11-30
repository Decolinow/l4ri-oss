using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class CoreToolingServiceExtensionsTests
{
    [Fact]
    public void RegistersAndResolvesTheSharedToolPipeline()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IAgentRegistry>());
        services.AddSingleton(Mock.Of<IIntegrationCatalogStore>());
        services.AddSingleton(Mock.Of<IModuleEnablementStore>());

        services.AddLariCoreToolingServices();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IToolRegistry));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IToolInvoker));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ModuleToolRegistrar));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IModuleActivationService));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<ModuleGatedToolRegistry>(provider.GetRequiredService<IToolRegistry>());
        // The composite invoker is wrapped so generation calls a tool makes are attributed to the run that called it.
        Assert.IsType<Lari.AI.Runtime.Billing.Generation.GenerationScopedToolInvoker>(provider.GetRequiredService<IToolInvoker>());
    }

    [Fact]
    public async Task Invoker_RefusesAToolWhoseModuleIsDisabledForTheTenant()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IAgentRegistry>());
        services.AddSingleton(Mock.Of<IIntegrationCatalogStore>());
        services.AddSingleton<IModuleEnablementStore>(new InMemoryModuleEnablementStore());
        services.AddLariCoreToolingServices();
        using var provider = services.BuildServiceProvider();

        var host = new GatedToolHost();
        await provider.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(
            host, moduleName: "m1", cancellationToken: TestContext.Current.CancellationToken);

        var result = await provider.GetRequiredService<IToolInvoker>().InvokeAsync(
            new ToolInvocationContext("c1", "gated_tool", "{}", AgentRunId.Create(), "t"),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("not enabled", result.Response);
        Assert.Equal(0, host.Calls);
    }

    [Fact]
    public async Task RegistersTheToolCallPipelineOverTheSharedInvokerAndRegistry()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IAgentRegistry>());
        services.AddSingleton(Mock.Of<IIntegrationCatalogStore>());
        services.AddSingleton<IModuleEnablementStore>(new InMemoryModuleEnablementStore());
        services.AddLariCoreToolingServices();
        using var provider = services.BuildServiceProvider();

        var pipeline = provider.GetRequiredService<IToolCallPipeline>();
        Assert.IsType<DefaultToolCallPipeline>(pipeline);
        Assert.Same(pipeline, provider.GetRequiredService<IToolCallPipeline>());

        await provider.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(
            new GatedToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var prepared = await pipeline.PrepareAsync(
            new ToolCallRequest(new ToolInvocationContext("c1", "gated_tool", "{}", AgentRunId.Create(), "t"), ToolCallOrigin.Hook),
            TestContext.Current.CancellationToken);
        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
    }

    [Fact]
    public void DeferredPipeline_ResolvesTheRegisteredPipelineOnFirstUse()
    {
        var services = new ServiceCollection();
        var real = Mock.Of<IToolCallPipeline>();
        services.AddSingleton(real);

        var deferred = new DeferredToolCallPipeline(services.BuildServiceProvider());

        var request = new ToolCallRequest(new ToolInvocationContext("c", "t", "{}", AgentRunId.Create(), "x"), ToolCallOrigin.Hook);
        _ = deferred.PrepareAsync(request, TestContext.Current.CancellationToken);
        Mock.Get(real).Verify(p => p.PrepareAsync(request, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class GatedToolHost
    {
        public int Calls { get; private set; }

        [ToolName("gated_tool")]
        public string Run()
        {
            Calls++;
            return "ran";
        }
    }
}
