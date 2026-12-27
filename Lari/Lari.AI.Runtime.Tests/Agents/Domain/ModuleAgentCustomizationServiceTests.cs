using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Domain;

public sealed class ModuleAgentCustomizationServiceTests
{
    [Fact]
    public void ResetRestoresModuleDefaultsKeepsIdentityAndPreservesExternalContributions()
    {
        var service = new ModuleAgentCustomizationService([new TestModuleHandler()]);
        var defaults = service.GetDefaults("tenant-a");
        var defaultParent = defaults.Single(agent => agent.Name == "Module Parent");
        var defaultChild = defaults.Single(agent => agent.Name == "Module Child");

        var currentChild = defaultChild with
        {
            Id = new AgentId(Guid.NewGuid()),
            VersionId = AgentVersionId.Create()
        };
        var externalAgent = AgentDefinitions.CreateDefault("External Specialist", "External") with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "other-module"
        };
        var currentParent = defaultParent with
        {
            Id = new AgentId(Guid.NewGuid()),
            VersionId = AgentVersionId.Create(),
            SystemPrompt = "Tenant-specific prompt",
            ModelId = "custom-model",
            Temperature = 0.9f,
            DelegationTargets = [currentChild.Id, externalAgent.Id],
            Tools =
            [
                .. defaultParent.Tools,
                new ToolDescriptor("external_tool", "External contribution", [])
                {
                    OwnerModule = "other-module"
                }
            ],
            IsEnabled = false
        };

        var reset = service.ApplyDefault(
            currentParent,
            defaultParent,
            defaults,
            [currentParent, currentChild, externalAgent]);

        Assert.Equal(currentParent.Id, reset.Id);
        Assert.Equal(currentParent.TenantId, reset.TenantId);
        Assert.False(reset.IsEnabled);
        Assert.Equal(defaultParent.SystemPrompt, reset.SystemPrompt);
        Assert.Equal(defaultParent.ModelId, reset.ModelId);
        Assert.Equal(defaultParent.Temperature, reset.Temperature);
        Assert.Contains(currentChild.Id, reset.DelegationTargets);
        Assert.Contains(externalAgent.Id, reset.DelegationTargets);
        Assert.Contains(reset.Tools, tool => tool.Name == "external_tool");
        Assert.False(service.IsCustomized(reset, reset));
        Assert.True(service.IsCustomized(currentParent, reset));
    }

    private sealed class LookupHandler : IModuleActivationHandler
    {
        public string ModuleName => "lookup";
        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;

        public async ValueTask<IReadOnlyList<AgentDefinition>> GetDefaultAgentsAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return [AgentDefinitions.CreateDefault("Looked up", "Model from the tenant's provider")];
        }
    }

    [Fact]
    public async Task TheDefaultsOfAHandlerThatLooksThemUpArriveWithThoseOfTheOthers()
    {
        var service = new ModuleAgentCustomizationService([new TestModuleHandler(), new LookupHandler()]);

        var defaults = await service.GetDefaultsAsync("tenant-a", TestContext.Current.CancellationToken);

        Assert.Equal(3, defaults.Count);
        Assert.Contains(defaults, agent => agent.Name == "Looked up");
    }

    [Fact]
    public void DefaultsAreOnlyAvailableForModuleAgentsOwnedByARegisteredHandler()
    {
        var service = new ModuleAgentCustomizationService([new TestModuleHandler()]);
        var defaults = service.GetDefaults("tenant-a");

        var custom = AgentDefinitions.CreateDefault("Custom", "Custom") with
        {
            TenantId = "tenant-a"
        };

        Assert.Null(service.FindDefault(custom, defaults));
        Assert.NotNull(service.FindDefault(defaults[0], defaults));
    }

    private sealed class TestModuleHandler : IModuleActivationHandler
    {
        public string ModuleName => "test-module";

        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public IReadOnlyList<AgentDefinition> GetDefaultAgents(string tenantId)
        {
            var child = AgentDefinitions.CreateDefault(
                "Module Child",
                "Child",
                systemPrompt: "Default child",
                modelId: "default-model") with
            {
                TenantId = tenantId,
                Kind = AgentKind.Module,
                OwnerModule = ModuleName
            };
            var parent = AgentDefinitions.CreateDefault(
                "Module Parent",
                "Parent",
                systemPrompt: "Default parent",
                modelId: "default-model",
                delegationTargets: [child.Id]) with
            {
                TenantId = tenantId,
                Kind = AgentKind.Module,
                OwnerModule = ModuleName
            };
            return [parent, child];
        }
    }
}
