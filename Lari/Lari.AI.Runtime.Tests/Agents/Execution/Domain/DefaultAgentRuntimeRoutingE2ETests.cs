using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Application;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class DefaultAgentRuntimeRoutingE2ETests
{
    [Fact]
    public async Task RunAsync_DefaultAgent_PromptAndToolsUseSameAuthorizedFirstLevelAgents()
    {
        var specialist = AgentDefinitions.CreateDefault(
            "Calendar Scheduler",
            "Schedules meetings.") with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "calendar"
        };
        var moduleAssistant = AgentDefinitions.CreateDefault(
            "Calendar Assistant",
            "Manages calendar work.",
            delegationTargets: [specialist.Id]) with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "calendar"
        };
        var independentAgent = AgentDefinitions.CreateDefault(
            "Research Assistant",
            "Handles independent research.") with
        {
            TenantId = "tenant-a",
            Kind = AgentKind.Module,
            OwnerModule = "research"
        };
        var defaultAgent = DefaultAgentDefinitionFactory.Create();
        var registry = new InMemoryAgentRegistry(
            [defaultAgent, moduleAssistant, specialist, independentAgent]);

        var chatClient = new Mock<IChatClient>();
        ChatOptions? observedOptions = null;
        IReadOnlyList<ChatMessage>? observedMessages = null;
        chatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>(
                (messages, options, _) =>
                {
                    observedOptions = options;
                    observedMessages = messages.ToArray();
                })
            .Returns(ToAsyncEnumerable(new ChatResponse(
                new ChatMessage(ChatRole.Assistant, "Roteamento concluído."))));

        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            $"lari-default-agent-tools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        var toolRegistry = new InMemoryToolRegistry(registry);
        var runStore = new InMemoryRunStore();
        var skillCatalog = new InMemorySkillCatalog(BuiltInSkillDefinitions.All());
        var skillActivationStore = new InMemorySkillActivationStore();
        await toolRegistry.RegisterAsync(
            new FileSystemTools(workingDirectory),
            cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(
            new SystemTools(),
            cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(
            new MemoryTools(Mock.Of<IMemoryService>()),
            cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(
            new RagRetrievalTool(Mock.Of<IRagManagementService>()),
            cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(
            new RagDocumentSearchTool(Mock.Of<IRagManagementService>()),
            cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(
            new SkillTools(skillCatalog, skillActivationStore, runStore, registry),
            cancellationToken: TestContext.Current.CancellationToken);

        var exposurePolicy = new Mock<IToolExposurePolicy>();
        exposurePolicy
            .Setup(policy => policy.CanExecuteToolAsync(
                It.IsAny<ToolDescriptor>(),
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        exposurePolicy
            .Setup(policy => policy.CanRunAgentAsync(
                It.IsAny<AgentDefinition>(),
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var topology = new DefaultAgentTopologyResolver(
            registry,
            new PredicateAgentAccessPolicy(agent => agent.Id != moduleAssistant.Id));
        var placeholderProvider = new DefaultAgentRoutingPlaceholderProvider(registry, topology);
        var placeholderSubstitution = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            new InMemoryPlaceholderRegistry(),
            null,
            runtimeProviders: [placeholderProvider]);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object),
            toolRegistry: toolRegistry,
            runStore: runStore,
            skillCatalog: skillCatalog,
            skillActivationStore: skillActivationStore,
            toolExposurePolicy: exposurePolicy.Object,
            placeholderSubstitutionService: placeholderSubstitution,
            agentTopologyResolver: topology);

        await runtime.RunAsync(
                new AgentRunRequest(defaultAgent.Id, "Preciso organizar uma reunião.")
                {
                    TenantId = "tenant-a",
                    UserId = "user-a"
                },
                TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var exposedTools = observedOptions!.Tools!
            .OfType<AIFunction>()
            .Select(tool => tool.Name)
            .ToArray();

        Assert.Contains("delegate_to_research_assistant", exposedTools);
        Assert.DoesNotContain("delegate_to_calendar_assistant", exposedTools);
        Assert.DoesNotContain("delegate_to_calendar_scheduler", exposedTools);
        var systemPrompt = Assert.Single(observedMessages!, message => message.Role == ChatRole.System).Text;
        Assert.Contains("Research Assistant", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Calendar Assistant", systemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Calendar Scheduler", systemPrompt, StringComparison.Ordinal);
        Assert.Contains(SkillTools.SearchSkillsToolName, exposedTools);
        Assert.Contains(SkillTools.ReadSkillToolName, exposedTools);
        Assert.DoesNotContain("read_file", exposedTools);
        Assert.DoesNotContain("find_in_file", exposedTools);
        Assert.DoesNotContain("write_file", exposedTools);
        Assert.DoesNotContain("get_environment_variable", exposedTools);
        Assert.DoesNotContain("get_system_information", exposedTools);
        Assert.DoesNotContain("search_memory", exposedTools);
        Assert.DoesNotContain("save_memory", exposedTools);
        Assert.DoesNotContain("search_knowledge_base", exposedTools);
        Assert.DoesNotContain("search_document", exposedTools);

        Directory.Delete(workingDirectory, recursive: true);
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

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(ChatResponse response)
    {
        var message = response.Messages.FirstOrDefault();
        if (message is not null)
        {
            yield return new ChatResponseUpdate
            {
                Role = message.Role,
                Contents = message.Contents,
                FinishReason = response.FinishReason
            };
        }

        await Task.Yield();
    }
}
