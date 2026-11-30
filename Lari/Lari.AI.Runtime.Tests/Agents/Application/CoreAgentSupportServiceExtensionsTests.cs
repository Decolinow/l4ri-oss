using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Placeholders.Application;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class CoreAgentSupportServiceExtensionsTests
{
    [Fact]
    public void RegistersGenericAgentHooksAndPlaceholderService()
    {
        var services = new ServiceCollection();
        AddPlaceholderDependencies(services);

        services.AddLariCoreAgentSupportServices();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<DefaultHookService>(provider.GetRequiredService<IHookService>());
        Assert.IsType<DefaultHookExecutor>(provider.GetRequiredService<IHookExecutor>());
        Assert.IsType<DefaultPlaceholderTextSubstitutionService>(
            provider.GetRequiredService<IPlaceholderTextSubstitutionService>());
    }

    [Fact]
    public void PreservesHostOverridesAndIsIdempotent()
    {
        var hookExecutor = Mock.Of<IHookExecutor>();
        var hookService = Mock.Of<IHookService>();
        var placeholders = Mock.Of<IPlaceholderTextSubstitutionService>();
        var services = new ServiceCollection();
        services.AddSingleton<IHookExecutor>(hookExecutor);
        services.AddSingleton<IHookService>(hookService);
        services.AddSingleton<IPlaceholderTextSubstitutionService>(placeholders);

        services.AddLariCoreAgentSupportServices();
        services.AddLariCoreAgentSupportServices();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IHookExecutor));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IHookService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IPlaceholderTextSubstitutionService));
        using var provider = services.BuildServiceProvider();
        Assert.Same(hookExecutor, provider.GetRequiredService<IHookExecutor>());
        Assert.Same(hookService, provider.GetRequiredService<IHookService>());
        Assert.Same(placeholders, provider.GetRequiredService<IPlaceholderTextSubstitutionService>());
    }

    private static void AddPlaceholderDependencies(IServiceCollection services)
    {
        services.AddSingleton(Mock.Of<IPlaceholderRegistry>());
        services.AddSingleton(Mock.Of<ISecretStore>());
        services.AddSingleton(Mock.Of<ISecretEncryptionService>());
        services.AddSingleton(Mock.Of<IPromptCatalog>());
        services.AddSingleton(Mock.Of<IToolRegistry>());
        services.AddSingleton(Mock.Of<IToolInvoker>());
        services.AddSingleton(Mock.Of<ILariAuthorizationService>());
    }
}
