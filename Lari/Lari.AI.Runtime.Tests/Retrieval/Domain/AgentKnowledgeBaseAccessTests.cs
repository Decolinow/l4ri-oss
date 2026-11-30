using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class AgentKnowledgeBaseAccessTests
{
    [Fact]
    public async Task RetrievalTools_DenyCollectionsNotAssignedToTheCurrentAgent()
    {
        var tenantId = "tenant-a";
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Restricted",
            VectorStoreName = "restricted"
        };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        var agent = AgentDefinitions.CreateDefault(
            "Specialist",
            "Only has access to a different collection.",
            knowledgeBases: ["allowed"] ) with
        { TenantId = tenantId };
        var registry = new InMemoryAgentRegistry([agent]);
        var knowledgeBases = new DefaultAgentKnowledgeBaseResolver(catalog);
        var runStore = new InMemoryRunStore();
        var runId = Lari.AI.Core.Runs.Domain.AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(
                runId,
                agent.Id,
                agent.VersionId,
                AgentRunState.Running,
                "input",
                tenantId,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        var management = Mock.Of<IRagManagementService>();
        var retrieval = new RagRetrievalTool(
            management,
            catalog,
            runStore: runStore,
            knowledgeBases: knowledgeBases,
            agents: registry);
        var documentTool = new RagDocumentSearchTool(
            management,
            catalog,
            runStore: runStore,
            knowledgeBases: knowledgeBases,
            agents: registry);
        var context = new ToolInvocationContext(
            "call-1",
            "search_knowledge_base",
            "{}",
            runId,
            tenantId);

        var collectionResult = await retrieval.SearchKnowledgeBase(
            context,
            "pricing",
            collection.VectorStoreName,
            TestContext.Current.CancellationToken);
        Assert.Contains("access denied", collectionResult, StringComparison.OrdinalIgnoreCase);

        var document = new RagDocumentRecord(
            Guid.CreateVersion7(),
            tenantId,
            collection.Id,
            "Restricted document",
            string.Empty,
            [],
            1,
            "restricted.txt",
            "text/plain",
            "secret",
            RagDocumentStatus.Ready,
            [],
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        await catalog.UpsertDocumentAsync(document, TestContext.Current.CancellationToken);

        var documentResult = await documentTool.SearchDocument(
            context,
            document.Id.ToString(),
            "secret",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("access denied", documentResult, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("wiring")]
    [InlineData("run")]
    [InlineData("agent")]
    public async Task RetrievalTools_DenyWhenAccessCannotBeVerified(string missing)
    {
        var fixture = await CreateFixtureAsync(missing);
        var management = Mock.Of<IRagManagementService>();
        var retrieval = missing == "wiring"
            ? new RagRetrievalTool(management, fixture.Catalog)
            : new RagRetrievalTool(
                management,
                fixture.Catalog,
                runStore: fixture.RunStore,
                knowledgeBases: fixture.KnowledgeBases,
                agents: fixture.Agents);

        var result = await retrieval.SearchKnowledgeBase(
            new ToolInvocationContext("call-1", "search_knowledge_base", "{}", fixture.RunId, fixture.TenantId),
            "pricing",
            fixture.Collection.VectorStoreName,
            TestContext.Current.CancellationToken);

        Assert.Contains("access denied", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("wiring")]
    [InlineData("run")]
    [InlineData("agent")]
    public async Task DocumentSearchTool_DenyWhenAccessCannotBeVerified(string missing)
    {
        var fixture = await CreateFixtureAsync(missing);
        var management = Mock.Of<IRagManagementService>();
        var documentTool = missing == "wiring"
            ? new RagDocumentSearchTool(management, fixture.Catalog)
            : new RagDocumentSearchTool(
                management,
                fixture.Catalog,
                runStore: fixture.RunStore,
                knowledgeBases: fixture.KnowledgeBases,
                agents: fixture.Agents);

        var result = await documentTool.SearchDocument(
            new ToolInvocationContext("call-1", "search_document", "{}", fixture.RunId, fixture.TenantId),
            fixture.Document.Id.ToString(),
            "secret",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("access denied", result, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a setup in which the run's agent is allowed to read the collection, then
    /// removes exactly one of the pieces needed to verify that access (<paramref name="missing"/>).
    /// </summary>
    private static async Task<AccessFixture> CreateFixtureAsync(string missing)
    {
        var tenantId = "tenant-a";
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Allowed",
            VectorStoreName = "allowed"
        };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);
        var document = new RagDocumentRecord(
            Guid.CreateVersion7(),
            tenantId,
            collection.Id,
            "Allowed document",
            string.Empty,
            [],
            1,
            "allowed.txt",
            "text/plain",
            "secret",
            RagDocumentStatus.Ready,
            [],
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        await catalog.UpsertDocumentAsync(document, TestContext.Current.CancellationToken);

        var agent = AgentDefinitions.CreateDefault(
            "Specialist",
            "Has access to the allowed collection.",
            knowledgeBases: [collection.VectorStoreName]) with
        { TenantId = tenantId };
        IEnumerable<AgentDefinition> agents = missing == "agent" ? [] : [agent];
        var registry = new InMemoryAgentRegistry(agents);
        var runStore = new InMemoryRunStore();
        var runId = Lari.AI.Core.Runs.Domain.AgentRunId.Create();
        if (missing != "run")
        {
            await runStore.CreateAsync(
                new AgentRun(
                    runId,
                    agent.Id,
                    agent.VersionId,
                    AgentRunState.Running,
                    "input",
                    tenantId,
                    DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);
        }

        return new AccessFixture(
            tenantId,
            runId,
            collection,
            document,
            catalog,
            runStore,
            new DefaultAgentKnowledgeBaseResolver(catalog),
            registry);
    }

    private sealed record AccessFixture(
        string TenantId,
        Lari.AI.Core.Runs.Domain.AgentRunId RunId,
        RagCollectionRecord Collection,
        RagDocumentRecord Document,
        InMemoryRagCatalogStore Catalog,
        InMemoryRunStore RunStore,
        DefaultAgentKnowledgeBaseResolver KnowledgeBases,
        InMemoryAgentRegistry Agents);
}
