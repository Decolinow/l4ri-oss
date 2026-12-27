using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class KnowledgeScopeTests
{
    private const string Tenant = "tenant-a";

    [Theory]
    [InlineData(null, "brand-b", true)]
    [InlineData("brand-a", null, true)]
    [InlineData("brand-a", "brand-a", true)]
    [InlineData("brand-a", "brand-b", false)]
    public void IsVisible_HidesOnlyAnotherScope(string? label, string? runScope, bool visible)
        => Assert.Equal(visible, KnowledgeScope.IsVisible(label, runScope));

    [Fact]
    public async Task PinnedRun_PromptAndDelegationLeaveOutAnotherScope()
    {
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(Collection("Alpha policies", "brand-a"), TestContext.Current.CancellationToken);
        await catalog.UpsertCollectionAsync(Collection("Shared handbook", null), TestContext.Current.CancellationToken);
        var alpha = Specialist("Alpha Attendant") with { Tags = ["scope:brand-a"] };
        var shared = Specialist("Shared Attendant");
        var defaultAgent = DefaultAgentDefinitionFactory.Create() with
        {
            KnowledgeBases = ["Alpha policies", "Shared handbook"]
        };
        var registry = new InMemoryAgentRegistry([defaultAgent, alpha, shared]);

        ChatOptions? observedOptions = null;
        IReadOnlyList<ChatMessage>? observedMessages = null;
        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((messages, options, _) =>
            {
                observedOptions = options;
                observedMessages = messages.ToArray();
            })
            .Returns(Answer());

        var topology = new DefaultAgentTopologyResolver(registry, knowledgeBases: new DefaultAgentKnowledgeBaseResolver(catalog));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object),
            runStore: new InMemoryRunStore(),
            placeholderSubstitutionService: DefaultPlaceholderTextSubstitutionService.CreateDefault(
                new InMemoryPlaceholderRegistry(),
                null,
                runtimeProviders: [new DefaultAgentRoutingPlaceholderProvider(registry, topology, catalog: catalog)]),
            agentTopologyResolver: topology,
            ragCatalog: catalog);

        await runtime.RunAsync(
                new AgentRunRequest(defaultAgent.Id, "What is the return policy of this brand?")
                {
                    TenantId = Tenant,
                    UserId = "user-a",
                    BrandId = "brand-b"
                },
                TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var tools = observedOptions!.Tools!.OfType<AIFunction>().Select(tool => tool.Name).ToArray();
        Assert.Contains("delegate_to_shared_attendant", tools);
        Assert.DoesNotContain("delegate_to_alpha_attendant", tools);
        var prompt = Assert.Single(observedMessages!, message => message.Role == ChatRole.System).Text;
        Assert.Contains("Shared handbook", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha policies", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha Attendant", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchTools_DenyACollectionOfAnotherScope()
    {
        var token = TestContext.Current.CancellationToken;
        var collection = Collection("Alpha policies", "brand-a");
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, token);
        var document = new RagDocumentRecord(
            Guid.CreateVersion7(), Tenant, collection.Id, "Returns", string.Empty, [], 1, "returns.txt", "text/plain",
            "secret", RagDocumentStatus.Ready, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await catalog.UpsertDocumentAsync(document, token);
        var agent = Specialist("Attendant") with { KnowledgeBases = ["Alpha policies"] };
        var registry = new InMemoryAgentRegistry([agent]);
        var runStore = new InMemoryRunStore();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Running, "input", Tenant, DateTimeOffset.UtcNow), token);
        var knowledgeBases = new DefaultAgentKnowledgeBaseResolver(catalog);
        var retrieval = new RagRetrievalTool(
            Mock.Of<IRagManagementService>(), catalog, runStore: runStore, knowledgeBases: knowledgeBases, agents: registry);
        var documentTool = new RagDocumentSearchTool(
            Mock.Of<IRagManagementService>(), catalog, runStore: runStore, knowledgeBases: knowledgeBases, agents: registry);
        var context = new ToolInvocationContext("call-1", "search_knowledge_base", "{}", runId, Tenant) { BrandId = "brand-b" };

        var search = await retrieval.SearchKnowledgeBase(context, "returns", "Alpha policies", token);
        var inside = await documentTool.SearchDocument(context, document.Id.ToString(), "returns", cancellationToken: token);
        var unnamed = await retrieval.SearchKnowledgeBase(context, "returns", cancellationToken: token);

        Assert.Contains("access denied", search, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied", inside, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alpha policies", unnamed, StringComparison.Ordinal);
    }

    private static RagCollectionRecord Collection(string name, string? scope) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Tenant,
        Name = name,
        VectorStoreName = name.Replace(' ', '-'),
        ScopeLabel = scope
    };

    private static AgentDefinition Specialist(string name) => AgentDefinitions.CreateDefault(name, "Answers customers.") with
    {
        TenantId = Tenant,
        Kind = AgentKind.Module,
        OwnerModule = "support"
    };

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
        await Task.Yield();
    }
}
