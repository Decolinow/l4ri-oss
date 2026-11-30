using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Providers.Infrastructure.InMemory;
using System.Reflection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public class SystemStatusTests
{
    [Fact]
    public async Task InMemoryProviderStore_Should_StoreAndRetrieveProviders()
    {
        // Arrange
        var store = new InMemoryProviderStore();
        var config = new ProviderConfiguration("TestProvider", "gpt-4", "key-123");

        // Act
        await store.UpsertAsync(config, ct: TestContext.Current.CancellationToken);
        var retrieved = await store.GetAsync("TestProvider", ct: TestContext.Current.CancellationToken);
        var list = await store.ListAsync(ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(retrieved);
        Assert.Equal("gpt-4", retrieved.ModelDefault);
        Assert.Single(list);
    }

    [Fact]
    public async Task DefaultLariStatusService_Should_ReturnAggregatedStatus()
    {
        // Arrange
        var mockAgentRegistry = new Mock<IAgentRegistry>();
        var mockToolRegistry = new Mock<IToolRegistry>();
        var mockProviderStore = new Mock<IProviderStore>();

        mockAgentRegistry.Setup(r => r.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AgentDefinition>
            {
                AgentDefinitions.CreateDefault("agent-1", "test agent")
            });

        mockToolRegistry.Setup(r => r.ListAsync(It.IsAny<ToolQuery>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ToolDescriptor> { new ToolDescriptor("test-tool", "desc", Array.Empty<ToolParameterDescriptor>()) });

        mockProviderStore.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfiguration> { new ProviderConfiguration("P1", "M1") });

        var service = new DefaultLariStatusService(
            mockAgentRegistry.Object,
            mockToolRegistry.Object,
            mockProviderStore.Object,
            new InMemoryModuleRegistry([]));

        // Act
        var status = await service.GetStatusAsync(ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, status.ToolCount);
        Assert.Equal(1, status.ProviderCount);
        Assert.Equal(1, status.AgentCount);
        var expectedVersion = typeof(DefaultLariStatusService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion
            .Split('+')[0];
        Assert.Equal(expectedVersion, status.Version);
        Assert.True(status.ComponentStatus.ContainsKey("AgentRegistry"));
    }

    [Fact]
    public async Task DefaultLariStatusService_ReportsModuleRegistryContents()
    {
        var mockAgentRegistry = new Mock<IAgentRegistry>();
        var mockToolRegistry = new Mock<IToolRegistry>();
        var mockProviderStore = new Mock<IProviderStore>();

        mockAgentRegistry.Setup(r => r.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AgentDefinition>());

        mockToolRegistry.Setup(r => r.ListAsync(It.IsAny<ToolQuery>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ToolDescriptor>());
        mockProviderStore.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfiguration>());

        var moduleRegistry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter"),
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
        ]);

        var service = new DefaultLariStatusService(
            mockAgentRegistry.Object,
            mockToolRegistry.Object,
            mockProviderStore.Object,
            moduleRegistry);

        var status = await service.GetStatusAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, status.Modules.Count);
        Assert.Contains(status.Modules, module => module.Name == "qdrant");
        Assert.Contains(status.Modules, module => module.Name == "openrouter"
            && module.Category == ModuleCategory.ModelProvider);
    }
}
