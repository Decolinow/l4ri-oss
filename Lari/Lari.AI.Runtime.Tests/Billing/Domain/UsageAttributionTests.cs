using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>
/// Embeddings and supporting model calls are billed to the user (and agent) that caused them: the ambient usage scope reaches the
/// ledger rows of RAG ingestion and search, tool calls and the background ingestion of a stored document, and the analytics
/// report folds those rows into the by-user, by-agent and by-model tables and the totals without counting a session's chat
/// completion twice.
/// </summary>
public sealed class UsageAttributionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- the ambient scope --------------------------------------------------------------------------------------------

    [Fact]
    public void NestedScopeOfTheSameTenantKeepsTheOuterUserAndAgent_AndAnotherTenantDoesNot()
    {
        using var outer = ModelCallUsageScope.Begin(new ModelCallAttribution("t", "u1", "s1", "r1", "a1"));
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("T", ModuleName: "rag", Collection: "docs")))
        {
            var inner = ModelCallUsageScope.Current!;
            Assert.Equal(("u1", "s1", "r1", "a1", "rag", "docs"), (inner.UserId, inner.SessionId, inner.RunId, inner.AgentId, inner.ModuleName, inner.Collection));
        }

        using (ModelCallUsageScope.Begin(new ModelCallAttribution("other", UserId: "u2")))
        {
            Assert.Equal("u2", ModelCallUsageScope.Current!.UserId);
            Assert.Null(ModelCallUsageScope.Current.AgentId);
            Assert.Null(ModelCallUsageScope.CurrentFor("t"));
        }

        Assert.Equal("u1", ModelCallUsageScope.Current!.UserId);
    }

    [Fact]
    public async Task TheTrackerFillsTheUserAndAgentFromTheScope_ButAnExplicitUserWinsAndAnotherTenantGetsNone()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));

        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t", "u1", AgentId: "a1")))
        {
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, "t", 10, cancellationToken: Ct);
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, "t", 11, userId: "explicit", cancellationToken: Ct);
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, "other-tenant", 12, cancellationToken: Ct);
        }

        await tracker.TrackAsync(EmbeddingUsagePurpose.RagIngest, "t", 13, cancellationToken: Ct);

        var rows = await store.ListAsync("t", cancellationToken: Ct);
        Assert.Equal(("u1", "a1"), (rows.Single(r => r.Tokens == 10).UserId, rows.Single(r => r.Tokens == 10).AgentId));
        Assert.Equal("explicit", rows.Single(r => r.Tokens == 11).UserId);
        Assert.Null(rows.Single(r => r.Tokens == 13).UserId);
        Assert.Null((await store.ListAsync("other-tenant", cancellationToken: Ct)).Single().UserId);
    }

    [Fact]
    public async Task AToolCallScopeCarriesTheUserSessionRunAndAgentToTheSearch()
    {
        var collection = new RagCollectionRecord { Id = Guid.CreateVersion7(), TenantId = "t", Name = "Docs", VectorStoreName = "docs" };
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, Ct);
        var agent = AgentDefinitions.CreateDefault(
            "Helper", "Answers from docs.", knowledgeBases: [collection.VectorStoreName]) with { TenantId = "t" };
        var runStore = new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunStore();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Running, "input", "t", DateTimeOffset.UtcNow), Ct);

        ModelCallAttribution? seen = null;
        var management = new Mock<IRagManagementService>();
        management
            .Setup(m => m.SearchCollectionWithSummaryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<Lari.AI.Core.Agents.Domain.AgentId?>(), It.IsAny<CancellationToken>()))
            .Callback(() => seen = ModelCallUsageScope.Current)
            .Returns(ValueTask.FromResult(new RagSearchOutcome([], RagSearchSummary.Empty)));
        var tool = new RagRetrievalTool(
            management.Object,
            catalog,
            runStore: runStore,
            knowledgeBases: new DefaultAgentKnowledgeBaseResolver(catalog),
            agents: new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry([agent]));
        var context = new ToolInvocationContext("c1", "search_knowledge_base", "{}", runId, "t") { UserId = "u1", SessionId = "s1" };

        await tool.SearchKnowledgeBase(context, "q", collection.VectorStoreName, Ct);

        Assert.NotNull(seen);
        Assert.Equal(
            ("t", "u1", "s1", runId.Value.ToString(), agent.Id.Value.ToString()),
            (seen.TenantId, seen.UserId, seen.SessionId, seen.RunId, seen.AgentId));
        Assert.Null(ModelCallUsageScope.Current);
    }

    [Fact]
    public async Task TheGenerationScopedToolInvokerAlsoOpensTheModelCallScope()
    {
        ModelCallAttribution? seen = null;
        var inner = new Mock<IToolInvoker>();
        inner.Setup(i => i.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => seen = ModelCallUsageScope.Current)
            .ReturnsAsync(new ToolInvocationResult("c1", "ok"));
        var invoker = new GenerationScopedToolInvoker(inner.Object);

        await invoker.InvokeAsync(
            new ToolInvocationContext("c1", "any", "{}", AgentRunId.Create(), "t") { UserId = "u1", SessionId = "s1" }, Ct);

        Assert.Equal(("t", "u1", "s1"), (seen!.TenantId, seen.UserId, seen.SessionId));
    }

    // ---- ingestion ----------------------------------------------------------------------------------------------------

    private sealed class Rig
    {
        public InMemoryEmbeddingUsageStore Usage { get; } = new();
        public InMemoryRagCatalogStore Catalog { get; } = new();
        public DefaultRagManagementService Service { get; }

        public Rig()
        {
            // A store that really deletes: a reindex embeds again only what is no longer stored.
            var vectors = new Lari.AI.VectorStorage.InMemory.Storage.InMemoryVectorStore();
            var rag = new DefaultRagService(
                vectors,
                new CapturingEmbeddingGenerator { Usage = new UsageDetails { TotalTokenCount = 40 } },
                new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(Usage)),
                tenantId: "t",
                embeddingModuleName: "openai");
            Service = new DefaultRagManagementService(
                Catalog, vectors, rag, new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2, maxTokensPerChunk: 20);
        }

        public static SaveRagDocumentCommand Command(string content = "Refunds are paid within 14 days.") =>
            new("Refunds", null, [], 3, "refunds.txt", "text/plain", content);
    }

    [Fact]
    public async Task IngestionStartedByARequestIsBilledToItsUser_AndTheDocumentRemembersWhoRequestedIt()
    {
        var rig = new Rig();
        var collection = await rig.Service.CreateCollectionAsync("t", new SaveRagCollectionCommand("Docs", "d", 2), Ct);

        RagDocumentRecord document;
        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t", "uploader")))
        {
            document = await rig.Service.AddDocumentAsync(collection.Id, "t", Rig.Command(), Ct);
        }

        Assert.Equal("uploader", document.RequestedByUserId);
        var rows = await rig.Usage.ListAsync("t", cancellationToken: Ct);
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.Equal("uploader", row.UserId));
        Assert.All(rows, row => Assert.Equal(EmbeddingUsagePurpose.RagIngest, row.Purpose));
    }

    [Fact]
    public async Task ABackgroundRunOfAStoredDocumentIsBilledToTheUserTheRecordKeeps_AndASystemReindexHasNone()
    {
        var rig = new Rig();
        var collection = await rig.Service.CreateCollectionAsync("t", new SaveRagCollectionCommand("Docs", "d", 2), Ct);
        var stored = await rig.Service.AddDocumentAsync(collection.Id, "t", Rig.Command(), Ct);
        Assert.Null(stored.RequestedByUserId);
        Assert.All(await rig.Usage.ListAsync("t", cancellationToken: Ct), row => Assert.Null(row.UserId));

        // No ambient scope here: the worker runs long after the request.
        Assert.Null(ModelCallUsageScope.Current);
        await rig.Service.Runner.RunAsync(
            collection, stored with { RequestedByUserId = "uploader", Status = RagDocumentStatus.Processing }, progress: null, Ct);

        var rows = await rig.Usage.ListAsync("t", cancellationToken: Ct);
        Assert.Contains(rows, row => row.UserId == "uploader");
        Assert.Contains(rows, row => row.UserId is null);
    }

    // ---- analytics ----------------------------------------------------------------------------------------------------

    private static EmbeddingUsageRecord Row(
        EmbeddingUsagePurpose purpose, int tokens, string? user, string? agent = null, string module = "openai",
        string? model = "embed-1", decimal? cost = null, bool estimated = false, string? session = null) =>
        new(Guid.NewGuid(), "t", purpose, tokens, user, session, null, agent, module, model, cost, "USD", Now.AddMinutes(-3))
        {
            IsEstimated = estimated
        };

    private static async Task<UsageAnalyticsReport> ReportAsync(ChatSession? session, params EmbeddingUsageRecord[] ledger)
    {
        var sessions = new InMemoryChatStore();
        if (session is not null) await sessions.UpsertAsync(session, cancellationToken: Ct);
        var usage = new InMemoryEmbeddingUsageStore();
        foreach (var record in ledger) await usage.RecordAsync(record, Ct);
        return await new UsageAnalyticsService(sessions, usage)
            .GetReportAsync("t", Now.AddDays(-1), Now.AddMinutes(1), Ct);
    }

    [Fact]
    public async Task EmbeddingAndSupportingUsageIsFoldedIntoTheUserAgentAndModelTablesAndTheTotals()
    {
        var session = new ChatSession(Guid.NewGuid(), "t", Now.AddMinutes(-10), "chat-user");
        var report = await ReportAsync(
            session,
            Row(EmbeddingUsagePurpose.RagIngest, 2_000_000, "uploader", cost: 20m),
            Row(EmbeddingUsagePurpose.RagSearch, 500, "chat-user", agent: "agent-1", estimated: true, cost: 0.5m),
            Row(EmbeddingUsagePurpose.Reranking, 300, "chat-user", agent: "agent-1", module: "anthropic", model: "claude-x", cost: 0.25m),
            Row(EmbeddingUsagePurpose.RagIngest, 1_000_000, null, cost: 10m),
            // A chat completion is a ledger row like the others: it is the chat part of the same user, agent and model tables.
            Row(EmbeddingUsagePurpose.ChatCompletion, 100, "chat-user", agent: "agent-1", session: session.Id.ToString(), module: "anthropic", model: "claude-x", cost: 2m));

        var uploader = Assert.Single(report.ByUser, row => row.UserId == "uploader");
        Assert.Equal((2_000_000L, 20m, 0), (uploader.TotalTokens, uploader.TotalCost, uploader.SessionCount));
        Assert.Equal((2_000_000L, 20m, 1, 0), (uploader.Supporting.Tokens, uploader.Supporting.Cost, uploader.Supporting.Calls, uploader.Supporting.EstimatedCalls));

        var chatUser = Assert.Single(report.ByUser, row => row.UserId == "chat-user");
        Assert.Equal(1, chatUser.SessionCount);
        Assert.Equal(100 + 500 + 300, chatUser.TotalTokens);
        Assert.Equal(2m + 0.5m + 0.25m, chatUser.TotalCost);
        Assert.Equal((800L, 0.75m, 2, 1), (chatUser.Supporting.Tokens, chatUser.Supporting.Cost, chatUser.Supporting.Calls, chatUser.Supporting.EstimatedCalls));

        var unattributed = Assert.Single(report.ByUser, row => row.UserId is null);
        Assert.Equal((1_000_000L, 10m), (unattributed.TotalTokens, unattributed.TotalCost));

        var agent = Assert.Single(report.ByAgent, row => row.AgentId == "agent-1");
        Assert.Equal((900L, 2.75m, 0), (agent.TotalTokens, agent.TotalCost, agent.SessionCount));
        Assert.Contains(report.ByAgent, row => row.AgentId is null && row.Supporting.Tokens == 3_000_000);

        var embeddingModel = Assert.Single(report.ByModel, row => row.ModelId == "embed-1");
        Assert.Equal(("openai", 3_000_500L, 30.5m), (embeddingModel.Provider, embeddingModel.TotalTokens, embeddingModel.TotalCost));
        Assert.Equal(3, embeddingModel.Supporting.Calls);

        // The rerank call and the chat completion share the model's row; only the rerank call is supporting usage.
        var claude = Assert.Single(report.ByModel, row => row.ModelId == "claude-x");
        Assert.Equal((400L, 2.25m, 1), (claude.TotalTokens, claude.TotalCost, claude.Supporting.Calls));

        Assert.Equal(100 + 2_000_000 + 500 + 300 + 1_000_000, report.TotalTokens);
        Assert.Equal(2m + 20m + 0.5m + 0.25m + 10m, report.TotalCost);
        Assert.Equal((3_000_800L, 30.75m, 4, 1), (report.Supporting.Tokens, report.Supporting.Cost, report.Supporting.Calls, report.Supporting.EstimatedCalls));
        // Every table adds up to the totals.
        Assert.Equal(report.TotalTokens, report.ByUser.Sum(row => row.TotalTokens));
        Assert.Equal(report.TotalCost, report.ByUser.Sum(row => row.TotalCost));
        Assert.Equal(report.TotalTokens, report.ByAgent.Sum(row => row.TotalTokens));
        Assert.Equal(report.TotalTokens, report.ByModel.Sum(row => row.TotalTokens));
        Assert.Equal(report.Supporting.Cost, report.ByModel.Sum(row => row.Supporting.Cost));
        Assert.Equal(report.Supporting.Tokens, report.EmbeddingByPurpose.Sum(row => row.Tokens));
    }

    [Fact]
    public async Task ARowWithoutAStoredCostCountsAsUnpricedAndAddsNoCost_NeverPricedLater()
    {
        var report = await ReportAsync(null, Row(EmbeddingUsagePurpose.RagSearch, 100, "u1", model: "text-embedding-3-small", module: "openrouter"));

        var user = Assert.Single(report.ByUser);
        Assert.Equal((100L, 0m, 1), (user.TotalTokens, user.TotalCost, user.Supporting.UnpricedCalls));
    }

    [Fact]
    public async Task WithoutALedgerTheReportHasTheSessionCountAndNoUsage()
    {
        var sessions = new InMemoryChatStore();
        await sessions.UpsertAsync(new ChatSession(Guid.NewGuid(), "t", Now.AddMinutes(-10), "u"), cancellationToken: Ct);

        var report = await new UsageAnalyticsService(sessions).GetReportAsync("t", Now.AddDays(-1), Now.AddMinutes(1), Ct);

        var user = Assert.Single(report.ByUser);
        Assert.Equal((0L, 0m, 1, 0), (user.TotalTokens, user.TotalCost, user.SessionCount, user.Supporting.Calls));
        Assert.Empty(report.ByModel);
    }
}
