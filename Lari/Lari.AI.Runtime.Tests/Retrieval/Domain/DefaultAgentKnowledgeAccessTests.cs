using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>The built-in orchestrator may search the collections configured on it and no others, like every agent.</summary>
public sealed class DefaultAgentKnowledgeAccessTests
{
    private const string Tenant = "tenant-a";

    [Theory]
    [InlineData("handbook", true)]
    [InlineData("payroll", false)]
    [InlineData("unbound", false)]
    public async Task Search_FollowsOnlyTheCollectionsOfTheOrchestrator(string collection, bool allowed)
    {
        var world = await World.CreateAsync(["handbook"]);

        var result = await world.SearchAsync(collection);
        var documentResult = await world.SearchDocumentAsync(collection);

        Assert.Equal(!allowed, result.Contains("access denied", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(!allowed, documentResult.Contains("access denied", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WithoutConfiguredCollections_TheOrchestratorSearchesNothing()
    {
        var world = await World.CreateAsync([]);

        // "payroll" is listed by a specialist and "unbound" by no agent: neither opens it to the orchestrator.
        Assert.Contains("access denied", await world.SearchAsync("payroll"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied", await world.SearchAsync("unbound"), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("No knowledge collection is available", await world.SearchAsync());
    }

    [Fact]
    public async Task SearchWithoutACollection_NamesTheConfiguredOnes()
    {
        var world = await World.CreateAsync(["handbook"]);

        var result = await world.SearchAsync();

        Assert.Contains("handbook", result, StringComparison.Ordinal);
        Assert.DoesNotContain("payroll", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "handbook" }, true)]
    public async Task RagCollectionsPlaceholder_ListsOnlyTheConfiguredCollections(string[] configured, bool seesHandbook)
    {
        var world = await World.CreateAsync(configured);
        var provider = new DefaultAgentRoutingPlaceholderProvider(
            world.Agents,
            new DefaultAgentTopologyResolver(world.Agents, knowledgeBases: world.Resolver),
            catalog: world.Catalog,
            knowledgeBases: world.Resolver);

        var listed = await provider.ResolveAsync(
            "defaultAgent.ragCollections",
            new PlaceholderResolutionContext
            {
                RunId = AgentRunId.Create(),
                AgentId = world.Orchestrator.Id,
                AgentName = world.Orchestrator.Name,
                TenantId = Tenant,
                UserId = "user-a",
                Trust = PlaceholderTrust.OperatorTemplate
            },
            TestContext.Current.CancellationToken);

        Assert.NotNull(listed);
        Assert.Equal(seesHandbook, listed.Contains("handbook", StringComparison.Ordinal));
        Assert.DoesNotContain("payroll", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("unbound", listed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfiguredCollection_OffersTheSearchToolsToTheOrchestrator()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var orchestrator = DefaultAgentDefinitionFactory.Create() with { SkillBindings = [], KnowledgeBases = ["handbook"] };
        var agents = new InMemoryAgentRegistry([orchestrator]);
        var toolRegistry = new InMemoryToolRegistry(agents);
        await toolRegistry.RegisterAsync(new RagRetrievalTool(Mock.Of<IRagManagementService>()), cancellationToken: cancellationToken);
        await toolRegistry.RegisterAsync(new RagDocumentSearchTool(Mock.Of<IRagManagementService>()), cancellationToken: cancellationToken);
        ChatOptions? observed = null;
        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((_, options, _) => observed = options)
            .Returns(Answer());
        var exposure = new Mock<IToolExposurePolicy>();
        exposure
            .Setup(policy => policy.CanExecuteToolAsync(
                It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        exposure
            .Setup(policy => policy.CanRunAgentAsync(
                It.IsAny<AgentDefinition>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agents,
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object),
            toolRegistry: toolRegistry,
            runStore: new InMemoryRunStore(),
            toolExposurePolicy: exposure.Object);

        await runtime.RunAsync(
                new AgentRunRequest(orchestrator.Id, "What does the handbook say?") { TenantId = Tenant, UserId = "user-a" },
                cancellationToken)
            .ToListAsync(cancellationToken);

        var names = observed!.Tools!.OfType<AIFunction>().Select(tool => tool.Name).ToArray();
        Assert.Contains("search_knowledge_base", names);
        Assert.Contains("search_document", names);
    }

    [Fact]
    public async Task ATenantAssignment_SurvivesRepeatedRegistrationAndAChangedDefinition()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var inner = new InMemoryAgentRegistry([]);
        var overrides = new InMemoryAgentOverrideStore();
        var overlay = new AgentOverlayRegistry(inner, overrides);
        var registration = new DefaultAgentRegistrationService(overlay);
        var registered = await registration.EnsureRegisteredAsync(cancellationToken: cancellationToken);
        var patch = AgentOverrideMerger.Diff(registered, registered with { KnowledgeBases = ["handbook"] });
        await overrides.UpsertAsync(
            new AgentOverride(Tenant, registered.Id.Value, patch, 1, DateTimeOffset.UtcNow, "admin"), cancellationToken);

        // A new model is a changed definition, so this registers a new version of the shared agent.
        await registration.EnsureRegisteredAsync(
            DefaultAgentOptions.CreateCore("openrouter", "vendor/model"), cancellationToken);

        var effective = await overlay.GetAsync(registered.Id, Tenant, cancellationToken: cancellationToken);
        Assert.Equal(["handbook"], effective!.KnowledgeBases);
        Assert.Equal("vendor/model", effective.ModelId);
    }

    [Fact]
    public async Task AMigration_KeepsTheCollectionsStoredOnTheDefinition()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var agents = new InMemoryAgentRegistry([DefaultAgentDefinitionFactory.Create() with { KnowledgeBases = ["handbook"] }]);

        var migrated = await new DefaultAgentRegistrationService(agents).EnsureRegisteredAsync(
            DefaultAgentOptions.CreateCore("openrouter", "vendor/model"), cancellationToken);

        Assert.Equal("vendor/model", migrated.ModelId);
        Assert.Equal(["handbook"], migrated.KnowledgeBases);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.") { FinishReason = ChatFinishReason.Stop };
        await Task.Yield();
    }

    private sealed class World
    {
        public required InMemoryRagCatalogStore Catalog { get; init; }
        public required InMemoryAgentRegistry Agents { get; init; }
        public required InMemoryRunStore Runs { get; init; }
        public required DefaultAgentKnowledgeBaseResolver Resolver { get; init; }
        public required AgentDefinition Orchestrator { get; init; }
        public required Dictionary<string, Guid> Documents { get; init; }

        public static async Task<World> CreateAsync(string[] configured)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var catalog = new InMemoryRagCatalogStore();
            var documents = new Dictionary<string, Guid>();
            foreach (var name in (string[])["handbook", "payroll", "unbound"])
            {
                var collection = new RagCollectionRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = Tenant,
                    Name = name,
                    VectorStoreName = name
                };
                await catalog.UpsertCollectionAsync(collection, cancellationToken);
                var document = new RagDocumentRecord(
                    Guid.CreateVersion7(), Tenant, collection.Id, name, string.Empty, [], 1, name + ".txt", "text/plain",
                    "content", RagDocumentStatus.Ready, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                await catalog.UpsertDocumentAsync(document, cancellationToken);
                documents[name] = document.Id;
            }

            var specialist = AgentDefinitions.CreateDefault("Payroll", "Specialist.", knowledgeBases: ["payroll", "handbook"]) with
            {
                TenantId = Tenant
            };
            var orchestrator = DefaultAgentDefinitionFactory.Create() with { KnowledgeBases = configured };

            return new World
            {
                Catalog = catalog,
                Agents = new InMemoryAgentRegistry([orchestrator, specialist]),
                Runs = new InMemoryRunStore(),
                Resolver = new DefaultAgentKnowledgeBaseResolver(catalog),
                Orchestrator = orchestrator,
                Documents = documents
            };
        }

        public async Task<string> SearchAsync(string? collection = null)
        {
            var management = new Mock<IRagManagementService>();
            management
                .Setup(service => service.SearchCollectionWithSummaryAsync(
                    It.IsAny<string>(), Tenant, "query", It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RagSearchOutcome([], RagSearchSummary.Empty));
            var tool = new RagRetrievalTool(
                management.Object, Catalog, runStore: Runs, knowledgeBases: Resolver, agents: Agents);
            var context = await ContextAsync();
            return collection is null
                ? await tool.SearchKnowledgeBase(context, "query", cancellationToken: TestContext.Current.CancellationToken)
                : await tool.SearchKnowledgeBase(context, "query", collection, TestContext.Current.CancellationToken);
        }

        public async Task<string> SearchDocumentAsync(string collection)
        {
            var management = new Mock<IRagManagementService>();
            management
                .Setup(service => service.SearchDocumentAsync(
                    Documents[collection], Tenant, "query", It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((
                    (await Catalog.GetDocumentAsync(Documents[collection], Tenant, TestContext.Current.CancellationToken))!,
                    (IReadOnlyList<RagQueryResult>)[]));
            var tool = new RagDocumentSearchTool(
                management.Object, Catalog, runStore: Runs, knowledgeBases: Resolver, agents: Agents);
            return await tool.SearchDocument(
                await ContextAsync(),
                Documents[collection].ToString(),
                "query",
                cancellationToken: TestContext.Current.CancellationToken);
        }

        private async Task<ToolInvocationContext> ContextAsync()
        {
            var runId = AgentRunId.Create();
            await Runs.CreateAsync(
                new AgentRun(runId, Orchestrator.Id, Orchestrator.VersionId, AgentRunState.Running, "input", Tenant, DateTimeOffset.UtcNow)
                {
                    UserId = "user-a"
                },
                TestContext.Current.CancellationToken);
            return new ToolInvocationContext("call-1", "search_knowledge_base", "{}", runId, Tenant);
        }
    }
}
