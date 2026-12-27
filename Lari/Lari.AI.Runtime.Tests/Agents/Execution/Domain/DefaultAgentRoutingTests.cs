using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class DefaultAgentRoutingTests
{
    [Fact]
    public async Task CompositionExtension_RegistersAndEnsuresTheBuiltInOrchestrator()
    {
        var registry = new InMemoryAgentRegistry();
        var services = new ServiceCollection()
            .AddSingleton<IMutableAgentRegistry>(registry)
            .AddSingleton<IAgentRegistry>(registry)
            .AddSingleton<IRagCatalogStore>(new InMemoryRagCatalogStore())
            .AddLariAgentOrchestration();
        using var provider = services.BuildServiceProvider();

        var registered = await provider.EnsureLariDefaultAgentAsync(
            new DefaultAgentOptions
            {
                ChatClientName = "test-client",
                ModelId = "test-model"
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(AgentKind.BuiltInDefaultOrchestrator, registered.Kind);
        Assert.Same(registry, provider.GetRequiredService<IMutableAgentRegistry>());
        Assert.NotNull(provider.GetRequiredService<IAgentTopologyResolver>());
    }

    [Fact]
    public async Task RegistrationService_InstallsBuiltInWithoutEnablingTheProviderModule()
    {
        var inner = new InMemoryAgentRegistry();
        var gated = new ModuleGatedAgentRegistry(
            inner,
            new InMemoryModuleEnablementStore());
        var service = new DefaultAgentRegistrationService(gated);

        var registered = await service.EnsureRegisteredAsync(
            new DefaultAgentOptions
            {
                ChatClientName = "OpenRouter",
                ModelId = "test-model"
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(AgentKind.BuiltInDefaultOrchestrator, registered.Kind);
        Assert.Single(await inner.ListAsync(string.Empty, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegistrationService_MigratesLegacySharedAgentAndPreservesItsId()
    {
        var legacy = AgentDefinitions.CreateDefault("DefaultAgent", "Legacy shared assistant.") with
        {
            TenantId = string.Empty,
            ChatClientName = "legacy-provider",
            ModelId = "legacy-model"
        };
        var registry = new InMemoryAgentRegistry([legacy]);
        var service = new DefaultAgentRegistrationService(registry);

        var migrated = await service.EnsureRegisteredAsync(
            DefaultAgentOptions.CreateCore("core-provider", "core-model"),
            TestContext.Current.CancellationToken);
        var registered = await registry.ListAsync(string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(legacy.Id, migrated.Id);
        Assert.Equal(AgentKind.BuiltInDefaultOrchestrator, migrated.Kind);
        Assert.Equal("core-provider", migrated.ChatClientName);
        Assert.Equal("core-model", migrated.ModelId);
        var onlyRegistered = Assert.Single(registered);
        Assert.Equal(legacy.Id, onlyRegistered.Id);
        Assert.Equal(AgentKind.BuiltInDefaultOrchestrator, onlyRegistered.Kind);
    }

    [Fact]
    public async Task RegistrationService_ReusesCurrentBuiltInWithoutCreatingAnotherVersion()
    {
        var options = DefaultAgentOptions.CreateCore("core-provider", "core-model");
        var registry = new InMemoryAgentRegistry();
        var service = new DefaultAgentRegistrationService(registry);

        var first = await service.EnsureRegisteredAsync(options, TestContext.Current.CancellationToken);
        var second = await service.EnsureRegisteredAsync(options, TestContext.Current.CancellationToken);
        var registered = await registry.ListAsync(string.Empty, TestContext.Current.CancellationToken);

        Assert.Same(first, second);
        var onlyRegistered = Assert.Single(registered);
        Assert.Equal(first.Id, onlyRegistered.Id);
    }

    [Fact]
    public async Task TopologyResolver_ReturnsOnlyVisibleFirstLevelAgents()
    {
        var child = AgentDefinitions.CreateDefault("Calendar Scheduler", "Schedules meetings.") with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "calendar"
        };
        var root = AgentDefinitions.CreateDefault(
            "Calendar Assistant",
            "Manages calendar work.",
            delegationTargets: [child.Id]) with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "calendar"
        };
        var standalone = AgentDefinitions.CreateDefault(
            "General Research",
            "Handles independent research.") with
        { TenantId = "tenant-a" };
        var defaultAgent = DefaultAgentDefinitionFactory.Create();
        var registry = new InMemoryAgentRegistry([defaultAgent, root, child, standalone]);
        var resolver = new DefaultAgentTopologyResolver(registry);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            defaultAgent.Id,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, snapshot.FirstLevelAgents.Count);
        Assert.Contains(snapshot.FirstLevelAgents, agent => agent.Name == root.Name);
        Assert.Contains(snapshot.FirstLevelAgents, agent => agent.Name == standalone.Name);
        Assert.DoesNotContain(snapshot.FirstLevelAgents, agent => agent.Name == child.Name);
        Assert.DoesNotContain(snapshot.FirstLevelAgents, agent => agent.Name == defaultAgent.Name);
    }

    [Fact]
    public async Task TopologyResolver_DoesNotPromoteChildWhenParentIsDeniedByAccessPolicy()
    {
        var child = AgentDefinitions.CreateDefault("Private Child", "Owned by a restricted parent.") with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module
        };
        var parent = AgentDefinitions.CreateDefault(
            "Restricted Parent",
            "The user cannot run this parent.",
            delegationTargets: [child.Id]) with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module
        };
        var standalone = AgentDefinitions.CreateDefault("Allowed Standalone", "Independent agent.") with
        {
            TenantId = "tenant-a"
        };
        var registry = new InMemoryAgentRegistry([parent, child, standalone]);
        var accessPolicy = new PredicateAgentAccessPolicy(agent => agent.Id != parent.Id);
        var resolver = new DefaultAgentTopologyResolver(registry, accessPolicy);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            cancellationToken: TestContext.Current.CancellationToken);

        var onlyAgent = Assert.Single(snapshot.FirstLevelAgents);
        Assert.Equal(standalone.Id, onlyAgent.Id);
    }

    [Fact]
    public async Task TopologyResolver_DoesNotPromoteChildWhenParentIsDisabled()
    {
        var child = AgentDefinitions.CreateDefault("Disabled Parent Child", "Still structurally nested.") with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module
        };
        var parent = AgentDefinitions.CreateDefault(
            "Disabled Parent",
            "This parent is disabled.",
            delegationTargets: [child.Id]) with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            IsEnabled = false
        };
        var standalone = AgentDefinitions.CreateDefault("Enabled Standalone", "Independent agent.") with
        {
            TenantId = "tenant-a"
        };
        var registry = new InMemoryAgentRegistry([parent, child, standalone]);
        var resolver = new DefaultAgentTopologyResolver(registry);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            cancellationToken: TestContext.Current.CancellationToken);

        var onlyAgent = Assert.Single(snapshot.FirstLevelAgents);
        Assert.Equal(standalone.Id, onlyAgent.Id);
    }

    [Fact]
    public async Task TopologyResolver_AllVisibleParentOwnsEveryOtherFirstLevelCandidate()
    {
        var parent = AgentDefinitions.CreateDefault("Legacy Parent", "Delegates to all agents.") with
        {
            TenantId = "tenant-a",
            DelegationMode = AgentDelegationMode.AllVisibleAgents
        };
        var child = AgentDefinitions.CreateDefault("Legacy Child", "A child of the legacy parent.") with
        {
            TenantId = "tenant-a"
        };
        var standalone = AgentDefinitions.CreateDefault("Another Candidate", "Also delegated by the parent.") with
        {
            TenantId = "tenant-a"
        };
        var registry = new InMemoryAgentRegistry([parent, child, standalone]);
        var resolver = new DefaultAgentTopologyResolver(registry);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            cancellationToken: TestContext.Current.CancellationToken);

        var onlyAgent = Assert.Single(snapshot.FirstLevelAgents);
        Assert.Equal(parent.Id, onlyAgent.Id);
    }

    [Fact]
    public async Task TopologyResolver_DeniedAllVisibleParentDoesNotHideOtherAgents()
    {
        var parent = AgentDefinitions.CreateDefault("Restricted Legacy Parent", "Cannot be run by this user.") with
        {
            TenantId = "tenant-a",
            DelegationMode = AgentDelegationMode.AllVisibleAgents
        };
        var firstAgent = AgentDefinitions.CreateDefault("First Allowed Agent", "Available to the user.") with
        {
            TenantId = "tenant-a"
        };
        var secondAgent = AgentDefinitions.CreateDefault("Second Allowed Agent", "Also available to the user.") with
        {
            TenantId = "tenant-a"
        };
        var registry = new InMemoryAgentRegistry([parent, firstAgent, secondAgent]);
        var accessPolicy = new PredicateAgentAccessPolicy(agent => agent.Id != parent.Id);
        var resolver = new DefaultAgentTopologyResolver(registry, accessPolicy);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new[] { firstAgent.Id, secondAgent.Id }.OrderBy(id => id.Value),
            snapshot.FirstLevelAgents.Select(agent => agent.Id).OrderBy(id => id.Value));
    }

    [Fact]
    public async Task TopologyResolver_DisabledAllVisibleParentDoesNotHideOtherAgents()
    {
        var parent = AgentDefinitions.CreateDefault("Disabled Legacy Parent", "No longer active.") with
        {
            TenantId = "tenant-a",
            DelegationMode = AgentDelegationMode.AllVisibleAgents,
            IsEnabled = false
        };
        var firstAgent = AgentDefinitions.CreateDefault("First Available Agent", "Available independently.") with
        {
            TenantId = "tenant-a"
        };
        var secondAgent = AgentDefinitions.CreateDefault("Second Available Agent", "Available independently too.") with
        {
            TenantId = "tenant-a"
        };
        var registry = new InMemoryAgentRegistry([parent, firstAgent, secondAgent]);
        var resolver = new DefaultAgentTopologyResolver(registry);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            new[] { firstAgent.Id, secondAgent.Id }.OrderBy(id => id.Value),
            snapshot.FirstLevelAgents.Select(agent => agent.Id).OrderBy(id => id.Value));
    }

    [Fact]
    public async Task TopologyResolver_IgnoresForeignTenantParentEdges()
    {
        var localAgent = AgentDefinitions.CreateDefault("Local Agent", "Belongs to this tenant.") with
        {
            TenantId = "tenant-a"
        };
        var foreignParent = AgentDefinitions.CreateDefault(
            "Foreign Parent",
            "Must not hide an agent in another tenant.",
            delegationTargets: [localAgent.Id]) with
        {
            TenantId = "tenant-b"
        };
        var registry = new InMemoryAgentRegistry([foreignParent, localAgent]);
        var resolver = new DefaultAgentTopologyResolver(registry);

        var snapshot = await resolver.ResolveAsync(
            "tenant-a",
            "user-a",
            cancellationToken: TestContext.Current.CancellationToken);

        var onlyAgent = Assert.Single(snapshot.FirstLevelAgents);
        Assert.Equal(localAgent.Id, onlyAgent.Id);
    }

    [Fact]
    public async Task DynamicRoutingPlaceholder_IncludesAgentAndItsKnowledgeBase()
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = "tenant-a",
            Name = "Calendar Policies",
            Description = "Approved calendar operating procedures.",
            VectorStoreName = "calendar-policies"
        };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        var specialist = AgentDefinitions.CreateDefault(
            "Calendar Assistant",
            "Helps users manage schedules and participants.",
            knowledgeBases: [collection.VectorStoreName]) with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "calendar"
        };
        var defaultAgent = DefaultAgentDefinitionFactory.Create();
        var registry = new InMemoryAgentRegistry([defaultAgent, specialist]);
        var knowledgeBases = new DefaultAgentKnowledgeBaseResolver(catalog);
        var topology = new DefaultAgentTopologyResolver(
            registry,
            knowledgeBases: knowledgeBases);
        var provider = new DefaultAgentRoutingPlaceholderProvider(registry, topology);
        var service = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            new InMemoryPlaceholderRegistry(),
            null,
            runtimeProviders: [provider]);

        var context = new PlaceholderResolutionContext
        {
            RunId = Lari.AI.Core.Runs.Domain.AgentRunId.Create(),
            AgentId = defaultAgent.Id,
            AgentName = defaultAgent.Name,
            TenantId = "tenant-a",
            UserId = "user-a",
            Trust = PlaceholderTrust.OperatorTemplate
        };
        var result = await service.SubstituteAsync(
            "${{defaultAgent.routingContext}}\n${{defaultAgent.knowledgeBases}}",
            context,
            TestContext.Current.CancellationToken);

        Assert.Contains("Calendar Assistant", result);
        Assert.Contains("Calendar Policies", result);
        Assert.Contains("Approved calendar operating procedures.", result);
        Assert.DoesNotContain("${{defaultAgent.routingContext}}", result);
    }

    [Fact]
    public async Task DynamicContext_IncludesAuthorizedCollectionsAndWorkspaceInventory()
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = "tenant-a",
            Name = "Product handbook",
            Description = "Approved product behavior and support guidance.",
            VectorStoreName = "product-handbook"
        };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        var defaultAgent = DefaultAgentDefinitionFactory.Create() with { KnowledgeBases = [collection.VectorStoreName] };
        var registry = new InMemoryAgentRegistry([defaultAgent]);
        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(tools => tools.GetDescriptorAsync(
                "search_knowledge_base",
                "tenant-a",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDescriptor("search_knowledge_base", "Searches knowledge.", []));
        var exposure = new Mock<IToolExposurePolicy>();
        exposure
            .Setup(policy => policy.CanExecuteToolAsync(
                It.IsAny<ToolDescriptor>(),
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var workspaceRoot = Path.Combine(
            Path.GetTempPath(),
            $"lari-default-agent-context-{Guid.NewGuid():N}");
        var workspace = new LocalAgentWorkspaceDirectory(workspaceRoot);
        var sessionRoot = workspace.GetSessionDirectory("tenant-a", "user-a", "session-a");
        Directory.CreateDirectory(Path.Combine(sessionRoot, "documents"));
        File.WriteAllText(Path.Combine(sessionRoot, "documents", "brief.txt"), "brief");

        try
        {
            var topology = new DefaultAgentTopologyResolver(registry);
            var provider = new DefaultAgentRoutingPlaceholderProvider(
                registry,
                topology,
                catalog: catalog,
                tools: toolRegistry.Object,
                toolExposurePolicy: exposure.Object,
                workspaceDirectory: workspace);
            var service = DefaultPlaceholderTextSubstitutionService.CreateDefault(
                new InMemoryPlaceholderRegistry(),
                null,
                runtimeProviders: [provider]);

            var context = new PlaceholderResolutionContext
            {
                RunId = Lari.AI.Core.Runs.Domain.AgentRunId.Create(),
                AgentId = defaultAgent.Id,
                AgentName = defaultAgent.Name,
                TenantId = "tenant-a",
                UserId = "user-a",
                SessionId = "session-a",
                Trust = PlaceholderTrust.OperatorTemplate
            };
            var result = await service.SubstituteAsync(
                "${{defaultAgent.ragCollections}}\n${{defaultAgent.workspaceContext}}",
                context,
                TestContext.Current.CancellationToken);

            Assert.Contains("Product handbook", result);
            Assert.Contains("Approved product behavior", result);
            Assert.Contains("files: 1; folders: 1", result);
        }
        finally
        {
            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DynamicContext_DoesNotExposeCollectionsWhenRetrievalIsUnauthorized()
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = "tenant-a",
            Name = "Restricted handbook",
            Description = "Confidential guidance.",
            VectorStoreName = "restricted-handbook"
        };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        var defaultAgent = DefaultAgentDefinitionFactory.Create();
        var registry = new InMemoryAgentRegistry([defaultAgent]);
        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(tools => tools.GetDescriptorAsync(
                "search_knowledge_base",
                "tenant-a",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDescriptor("search_knowledge_base", "Searches knowledge.", []));
        var exposure = new Mock<IToolExposurePolicy>();
        exposure
            .Setup(policy => policy.CanExecuteToolAsync(
                It.IsAny<ToolDescriptor>(),
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var provider = new DefaultAgentRoutingPlaceholderProvider(
            registry,
            new DefaultAgentTopologyResolver(registry),
            catalog: catalog,
            tools: toolRegistry.Object,
            toolExposurePolicy: exposure.Object);
        var service = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            new InMemoryPlaceholderRegistry(),
            null,
            runtimeProviders: [provider]);

        var result = await service.SubstituteAsync(
            "${{defaultAgent.ragCollections}}",
            new PlaceholderResolutionContext
            {
                RunId = Lari.AI.Core.Runs.Domain.AgentRunId.Create(),
                AgentId = defaultAgent.Id,
                AgentName = defaultAgent.Name,
                TenantId = "tenant-a",
                UserId = "user-a",
                Trust = PlaceholderTrust.OperatorTemplate
            },
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain("Restricted handbook", result);
        Assert.Contains("none available", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DynamicContext_UsesDefaultsWhenPersistedContextSettingsAreMissing()
    {
        var defaultAgent = DefaultAgentDefinitionFactory.Create();
        var registry = new InMemoryAgentRegistry([defaultAgent]);
        var settingsStore = new Mock<ISystemSettingsStore>();
        settingsStore
            .Setup(settings => settings.GetAsync(
                "tenant-a",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                LariSystemSettings.CreateDefault("tenant-a") with
                {
                    DefaultAgentContext = null!
                });

        var provider = new DefaultAgentRoutingPlaceholderProvider(
            registry,
            new DefaultAgentTopologyResolver(registry),
            settingsStore: settingsStore.Object);
        var service = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            new InMemoryPlaceholderRegistry(),
            null,
            runtimeProviders: [provider]);

        var result = await service.SubstituteAsync(
            "${{defaultAgent.routingContext}}",
            new PlaceholderResolutionContext
            {
                RunId = Lari.AI.Core.Runs.Domain.AgentRunId.Create(),
                AgentId = defaultAgent.Id,
                AgentName = defaultAgent.Name,
                TenantId = "tenant-a",
                UserId = "user-a",
                Trust = PlaceholderTrust.OperatorTemplate
            },
            TestContext.Current.CancellationToken);

        Assert.Contains("first-level agents:", result);
        Assert.DoesNotContain("${{defaultAgent.routingContext}}", result);
    }

    private sealed class PredicateAgentAccessPolicy(Func<AgentDefinition, bool> canRun) : IAgentAccessPolicy
    {
        public ValueTask<bool> CanRunAsync(
            AgentDefinition agent,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(canRun(agent));
    }
}
