using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Hosting;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Hosting;

public sealed class LariCoreHostInitializationExtensionsTests
{
    private sealed class EditionTool
    {
        [LariTool("edition_startup_tool")]
        public string Execute() => "edition";
    }

    private sealed class ModuleTool
    {
        [LariTool("module_startup_tool")]
        public string Execute() => "module";
    }

    private sealed class RecordingActivationHandler(string moduleName) : IModuleActivationHandler
    {
        public string ModuleName { get; } = moduleName;
        public List<string> EnabledTenants { get; } = [];

        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken)
        {
            EnabledTenants.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task InitializeLariCoreHostAsync_PreservesCoreEditionModuleAndAgentComposition()
    {
        var module = new ModuleDescriptor(
            "edition-provider",
            ModuleCategory.ModelProvider,
            "Edition Provider")
        {
            Parameters =
            [
                new ModuleParameterDefinition(
                    "ApiKey",
                    "API key",
                    null,
                    IsRequired: true,
                    IsSecret: true)
            ]
        };
        var handler = new RecordingActivationHandler(module.Name);
        var moduleToolProvider = new Mock<IModuleToolProvider>();
        moduleToolProvider.Setup(provider => provider.ModuleName).Returns(module.Name);
        moduleToolProvider.Setup(provider => provider.GetTools(It.IsAny<IServiceProvider>()))
            .Returns((IServiceProvider services) =>
            {
                Assert.Contains(
                    services.GetRequiredService<InMemoryToolRegistry>().ListAll(),
                    tool => tool.Name == "edition_startup_tool");
                return [new ModuleTool()];
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(module);
        services.AddSingleton<IModuleRegistry, InMemoryModuleRegistry>();
        services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
        services.AddSingleton<IModuleActivationHandler>(handler);
        services.AddSingleton<IModuleActivationService, ModuleActivationService>();
        services.AddSingleton<IModuleToolProvider>(moduleToolProvider.Object);
        services.AddSingleton<InMemoryToolRegistry>();
        services.AddSingleton<ModuleToolRegistrar>();
        services.AddSingleton<IAgentWorkspaceDirectory>(new LocalAgentWorkspaceDirectory(
            Path.Combine(Path.GetTempPath(), "l4ri-host-init", Guid.NewGuid().ToString("N"))));
        services.AddSingleton(new HttpClient());
        var agentRegistry = new InMemoryAgentRegistry();
        services.AddSingleton<IAgentRegistry>(agentRegistry);
        services.AddSingleton<IMutableAgentRegistry>(agentRegistry);
        services.AddSingleton(Mock.Of<IMemoryService>());
        services.AddSingleton(Mock.Of<IRunStore>());
        services.AddSingleton(Mock.Of<ISkillCatalog>());
        services.AddSingleton(Mock.Of<ISkillActivationStore>());
        services.AddSingleton<DefaultAgentRegistrationService>();

        using var serviceProvider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:edition-provider:ApiKey"] = "configured-by-host"
            })
            .Build();

        await serviceProvider.InitializeLariCoreHostAsync(
            configuration,
            registerEditionToolsAsync: async (provider, cancellationToken) =>
            {
                var registeredCoreTools = provider
                    .GetRequiredService<InMemoryToolRegistry>()
                    .ListAll();
                Assert.Contains(registeredCoreTools, tool => tool.Name == "read_file");
                await provider.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(
                    new EditionTool(),
                    "product-module",
                    cancellationToken);
            },
            defaultAgentOptions: new DefaultAgentOptions
            {
                ChatClientName = "OpenRouter",
                ModelId = "test-model"
            },
            cancellationToken: TestContext.Current.CancellationToken);

        var registeredTools = serviceProvider.GetRequiredService<InMemoryToolRegistry>().ListAll();
        Assert.Contains(registeredTools, tool => tool.Name == "read_file" && tool.OwnerModule is null);
        Assert.Contains(registeredTools, tool => tool.Name == "edition_startup_tool" && tool.OwnerModule == "product-module");
        Assert.Contains(registeredTools, tool => tool.Name == "module_startup_tool" && tool.OwnerModule == module.Name);

        var enablement = await serviceProvider
            .GetRequiredService<IModuleEnablementStore>()
            .GetAsync("default", module.Name, TestContext.Current.CancellationToken);
        Assert.True(enablement.IsEnabled);
        Assert.Equal(["default"], handler.EnabledTenants);
        Assert.Contains(
            await agentRegistry.ListAsync(string.Empty, TestContext.Current.CancellationToken),
            agent => agent.Name == DefaultAgentDefinitionFactory.Name);
    }

    [Fact]
    public async Task BootstrapLariHostModulesAsync_ReplaysEnabledModulesAndPreservesExistingDecisions()
    {
        var enabledModule = new ModuleDescriptor("enabled-module", ModuleCategory.Plugins, "Enabled");
        var disabledModule = new ModuleDescriptor("disabled-module", ModuleCategory.Plugins, "Disabled")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", null, IsRequired: true, IsSecret: true)
            ]
        };
        var handler = new RecordingActivationHandler(enabledModule.Name);
        var enablementStore = new InMemoryModuleEnablementStore();
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", enabledModule.Name, true, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", disabledModule.Name, false, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        var activationService = new Mock<IModuleActivationService>();

        var services = new ServiceCollection();
        services.AddSingleton(enabledModule);
        services.AddSingleton(disabledModule);
        services.AddSingleton<IModuleRegistry, InMemoryModuleRegistry>();
        services.AddSingleton<IModuleEnablementStore>(enablementStore);
        services.AddSingleton<IModuleActivationHandler>(handler);
        services.AddSingleton<IModuleActivationService>(activationService.Object);

        using var serviceProvider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:disabled-module:ApiKey"] = "host-configured-but-explicitly-disabled"
            })
            .Build();

        await serviceProvider.BootstrapLariHostModulesAsync(
            configuration,
            tenantId: "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        activationService.Verify(
            service => service.ReplayActivationAsync(
                "tenant-a",
                enabledModule.Name,
                TestContext.Current.CancellationToken),
            Times.Once);
        activationService.Verify(
            service => service.SetEnabledAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(handler.EnabledTenants);
        Assert.False((await enablementStore.GetAsync(
            "tenant-a",
            disabledModule.Name,
            TestContext.Current.CancellationToken)).IsEnabled);
    }

    [Fact]
    public async Task BootstrapLariHostModulesAsync_AutoEnablesOnlyWhenEveryRequiredParameterIsHostConfigured()
    {
        var configuredModule = new ModuleDescriptor("configured-module", ModuleCategory.Plugins, "Configured")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", null, IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Region", "Region", null, IsRequired: true, IsSecret: false)
            ]
        };
        var incompleteModule = new ModuleDescriptor("incomplete-module", ModuleCategory.Plugins, "Incomplete")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API key", null, IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Region", "Region", null, IsRequired: true, IsSecret: false)
            ]
        };
        var activationService = new Mock<IModuleActivationService>();

        var services = new ServiceCollection();
        services.AddSingleton(configuredModule);
        services.AddSingleton(incompleteModule);
        services.AddSingleton<IModuleRegistry, InMemoryModuleRegistry>();
        services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
        services.AddSingleton<IModuleActivationService>(activationService.Object);

        using var serviceProvider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:configured-module:ApiKey"] = "host-key",
                ["Modules:configured-module:Region"] = "us-east-1",
                ["Modules:incomplete-module:ApiKey"] = "host-key"
            })
            .Build();

        await serviceProvider.BootstrapLariHostModulesAsync(
            configuration,
            cancellationToken: TestContext.Current.CancellationToken);

        activationService.Verify(
            service => service.SetEnabledAsync(
                "default",
                configuredModule.Name,
                true,
                "system",
                TestContext.Current.CancellationToken),
            Times.Once);
        activationService.Verify(
            service => service.SetEnabledAsync(
                It.IsAny<string>(),
                incompleteModule.Name,
                It.IsAny<bool>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
