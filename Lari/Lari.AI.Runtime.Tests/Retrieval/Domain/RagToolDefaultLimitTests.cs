using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>The default limit of <c>search_knowledge_base</c> is the one of the collection, not a number of the tool.</summary>
public sealed class RagToolDefaultLimitTests
{
    private static async Task<int> AskedLimitAsync(int limit)
    {
        var asked = -1;
        var management = new Mock<IRagManagementService>();
        management
            .Setup(m => m.SearchCollectionWithSummaryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, int requested, AgentId? _, CancellationToken _) => asked = requested)
            .Returns(ValueTask.FromResult(new RagSearchOutcome([], RagSearchSummary.Empty)));
        var collection = new RagCollectionRecord { Id = Guid.CreateVersion7(), TenantId = "t", Name = "Docs", VectorStoreName = "docs" };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);
        var agent = AgentDefinitions.CreateDefault("Helper", "Answers from docs.", knowledgeBases: ["docs"]) with { TenantId = "t" };
        var runStore = new InMemoryRunStore();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Running, "input", "t", DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        var tool = new RagRetrievalTool(
            management.Object,
            catalog,
            runStore: runStore,
            knowledgeBases: new DefaultAgentKnowledgeBaseResolver(catalog),
            agents: new InMemoryAgentRegistry([agent]));
        var context = new ToolInvocationContext("c1", "search_knowledge_base", "{}", runId, "t");

        await tool.SearchKnowledgeBase(context, "q", "docs", TestContext.Current.CancellationToken, limit);
        return asked;
    }

    [Fact]
    public async Task WithoutALimitTheToolAsksForTheCeilingSoTheCollectionMaxResultsDecides()
        => Assert.Equal(RagSearchLimits.MaxResultsCeiling, await AskedLimitAsync(0));

    [Fact]
    public async Task ALimitOfTheModelIsPassedAndClampedToTheCeiling()
    {
        Assert.Equal(2, await AskedLimitAsync(2));
        Assert.Equal(RagSearchLimits.MaxResultsCeiling, await AskedLimitAsync(500));
    }
}
