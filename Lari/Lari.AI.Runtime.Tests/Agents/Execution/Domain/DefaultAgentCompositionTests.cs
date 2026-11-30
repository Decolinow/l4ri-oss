using Lari.AI.Runtime.Tools.Pipeline;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Application;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class DefaultAgentCompositionTests
{
    [Fact]
    public async Task HostCompositionUsesOneTopologyResolverForPromptAndDelegateTools()
    {
        var child = AgentDefinitions.CreateDefault("Restricted Child", "Owned by a restricted parent.") with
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
        var allowedRoot = AgentDefinitions.CreateDefault("Allowed Root", "Available to this user.") with
        {
            TenantId = "tenant-a"
        };
        var defaultAgent = DefaultAgentDefinitionFactory.Create(
            DefaultAgentOptions.CreateCore("composition-test", "composition-model"));
        var registry = new InMemoryAgentRegistry([defaultAgent, parent, child, allowedRoot]);
        var accessPolicy = new PredicateAgentAccessPolicy(agent => agent.Id != parent.Id);
        var topology = new RecordingAgentTopologyResolver(
            new DefaultAgentTopologyResolver(registry, accessPolicy));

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

        var exposurePolicy = new Mock<IToolExposurePolicy>();
        exposurePolicy
            .Setup(policy => policy.CanExecuteToolAsync(
                It.IsAny<Lari.AI.Core.Tools.Domain.ToolDescriptor>(),
                It.IsAny<Lari.AI.Core.Tools.Domain.ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        exposurePolicy
            .Setup(policy => policy.CanRunAgentAsync(
                It.IsAny<AgentDefinition>(),
                It.IsAny<Lari.AI.Core.Tools.Domain.ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            $"lari-default-agent-composition-{Guid.NewGuid():N}");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:WorkingDirectory"] = workingDirectory
            })
            .Build();

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IMutableAgentRegistry>(registry);
            services.AddSingleton<IAgentRegistry>(registry);
            services.AddSingleton<IAgentAccessPolicy>(accessPolicy);
            services.AddSingleton<IAgentTopologyResolver>(topology);
            services.AddSingleton<IRagCatalogStore>(new InMemoryRagCatalogStore());
            services.AddSingleton<IChatClientProvider>(new DefaultChatClientProvider(chatClient.Object));
            services.AddSingleton<IToolRegistry>(new InMemoryToolRegistry(registry));
            services.AddSingleton<IToolInvoker>(Mock.Of<IToolInvoker>());
            services.AddSingleton<ILariAuthorizationService>(Mock.Of<ILariAuthorizationService>());
            services.AddSingleton<ISkillCatalog>(new InMemorySkillCatalog(BuiltInSkillDefinitions.All()));
            services.AddSingleton<ISkillActivationStore>(new InMemorySkillActivationStore());
            services.AddSingleton<IToolExposurePolicy>(exposurePolicy.Object);
            services.AddLariInMemoryRuntimeStores();
            services.AddLariInMemoryRunEventBus();
            services.AddLariAgentOrchestration();
            services.AddLariAgentExecutionRuntime(configuration);
            services.AddSingleton<IPlaceholderTextSubstitutionService>(serviceProvider =>
                DefaultPlaceholderTextSubstitutionService.CreateDefault(
                    serviceProvider.GetRequiredService<IPlaceholderRegistry>(),
                    serviceProvider.GetService<IToolCallPipeline>(),
                    runtimeProviders: serviceProvider.GetServices<IRuntimePlaceholderProvider>()));

            using var provider = services.BuildServiceProvider();
            var registeredTopology = provider.GetRequiredService<IAgentTopologyResolver>();
            Assert.Same(topology, registeredTopology);
            Assert.Contains(
                provider.GetServices<IRuntimePlaceholderProvider>(),
                placeholder => placeholder is DefaultAgentRoutingPlaceholderProvider);

            var runtime = provider.GetRequiredService<IAgentRuntime>();
            await runtime.RunAsync(
                    new AgentRunRequest(defaultAgent.Id, "Organize the request.")
                    {
                        TenantId = "tenant-a",
                        UserId = "user-a"
                    },
                    TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

            var delegateTools = observedOptions!.Tools!
                .OfType<AIFunction>()
                .Select(tool => tool.Name)
                .Where(name => name.StartsWith("delegate_to_", StringComparison.Ordinal))
                .ToArray();
            var systemPrompt = Assert.Single(
                observedMessages!,
                message => message.Role == ChatRole.System).Text;

            var onlyDelegateTool = Assert.Single(delegateTools);
            Assert.Equal("delegate_to_allowed_root", onlyDelegateTool);
            Assert.Contains("Allowed Root", systemPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Restricted Parent", systemPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Restricted Child", systemPrompt, StringComparison.Ordinal);
            Assert.Equal(2, topology.Requests.Count);
            Assert.All(topology.Requests, request =>
            {
                Assert.Equal("tenant-a", request.TenantId);
                Assert.Equal("user-a", request.UserId);
                Assert.Equal(defaultAgent.Id, request.RequestingAgentId);
            });
        }
        finally
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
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

    private sealed class PredicateAgentAccessPolicy(Func<AgentDefinition, bool> canRun) : IAgentAccessPolicy
    {
        public ValueTask<bool> CanRunAsync(
            AgentDefinition agent,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(canRun(agent));
    }

    private sealed record TopologyRequest(string TenantId, string UserId, AgentId? RequestingAgentId);

    private sealed class RecordingAgentTopologyResolver(IAgentTopologyResolver inner) : IAgentTopologyResolver
    {
        private readonly List<TopologyRequest> _requests = [];

        public IReadOnlyList<TopologyRequest> Requests => _requests;

        public async ValueTask<AgentTopologySnapshot> ResolveAsync(
            string tenantId,
            string userId,
            AgentId? requestingAgentId = null,
            CancellationToken cancellationToken = default)
        {
            _requests.Add(new TopologyRequest(tenantId, userId, requestingAgentId));
            return await inner.ResolveAsync(tenantId, userId, requestingAgentId, cancellationToken);
        }
    }
}
