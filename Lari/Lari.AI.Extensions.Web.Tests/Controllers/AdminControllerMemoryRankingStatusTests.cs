using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The retrieval facts of the memory ranking policy route (<c>/api/admin/memory/ranking-policy</c>): the effective values with their
/// source (template, agent, tenant, default), the strategy that would really run on this host, the memory graph recall flag, the chat
/// clients a reranker can be chosen from, the registered strategies and the limits.
/// </summary>
public sealed class AdminControllerMemoryRankingStatusTests
{
    private const string Tenant = "tenant-a";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Fixture
    {
        public InMemoryMemoryRankingPolicyStore Rankings { get; } = new();
        public InMemoryMemoryPolicyTemplateStore Templates { get; } = new();
        public Mock<IAgentRegistry> Agents { get; } = new();
        public AdminController Controller { get; }

        public Fixture(
            IReadOnlyList<MemoryRankingStrategyKind>? rankers = null,
            bool graphRecall = false,
            params string[] chatClients)
        {
            var chat = new Mock<IChatClientProvider>();
            chat.Setup(provider => provider.GetRegisteredClientNames()).Returns(chatClients);
            var rankerMocks = (rankers ?? [MemoryRankingStrategyKind.ScoreMerge])
                .Select(strategy =>
                {
                    var ranker = new Mock<IMemoryResultRanker>();
                    ranker.Setup(r => r.Strategy).Returns(strategy);
                    return ranker.Object;
                })
                .ToArray();
            var recall = new Mock<IMemoryGraphRecall>();
            recall.Setup(r => r.Enabled).Returns(graphRecall);

            Controller = new AdminController(
                Mock.Of<ISystemSettingsStore>(),
                Mock.Of<IUserAccessStore>(),
                Agents.Object,
                Mock.Of<IToolRegistry>(),
                Mock.Of<IBudgetStore>(),
                Mock.Of<IRagCatalogStore>(),
                Mock.Of<IIntegrationCatalogStore>(),
                chat.Object,
                Mock.Of<IModuleRegistry>(),
                new ConfigurationBuilder().Build(),
                Mock.Of<IMemoryPolicyStore>(),
                Mock.Of<IMemoryAuditStore>(),
                Mock.Of<ISecurityAuditStore>(),
                Mock.Of<IUsageAnalyticsService>(),
                Mock.Of<IBudgetProgressService>(),
                Mock.Of<IModuleEnablementStore>(),
                Mock.Of<IRagPolicyStore>(),
                Templates,
                Rankings,
                Mock.Of<ISkillCatalog>(),
                memoryRankers: rankerMocks,
                memoryGraphRecall: recall.Object)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            [new Claim(LariClaimTypes.TenantId, Tenant), new Claim(ClaimTypes.NameIdentifier, "admin-1")], "test"))
                    }
                }
            };
        }
    }

    private static readonly MemoryRankingStrategyKind[] AllStrategies =
    [
        MemoryRankingStrategyKind.ScoreMerge,
        MemoryRankingStrategyKind.RecencyImportance,
        MemoryRankingStrategyKind.ReciprocalRankFusion,
        MemoryRankingStrategyKind.WeightedFusion,
        MemoryRankingStrategyKind.GraphBoosted
    ];

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static UpdateMemoryRankingPolicyRequest Save(
        MemoryRankingStrategyKind strategy,
        int topKPerBackend = 20,
        int finalTopK = 5,
        double? minScore = null,
        bool rerank = false,
        string? rerankModelId = null,
        int? rerankCandidates = null)
        => new(
            strategy,
            topKPerBackend,
            finalTopK,
            MinScore: minScore,
            EnableCrossEncoderRerank: rerank,
            RerankModelId: rerankModelId,
            RerankCandidates: rerankCandidates);

    [Fact]
    public async Task ATenantWithoutAPolicy_ReportsTheDefaults_AndSaysSo()
    {
        var f = new Fixture(AllStrategies, false, "zeta", "Alpha");

        var body = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct));

        var effective = body.GetProperty("effective");
        Assert.Equal("default", effective.GetProperty("source").GetString());
        Assert.Equal("ScoreMerge", effective.GetProperty("strategy").GetString());
        Assert.Equal("ScoreMerge", effective.GetProperty("resolvedStrategy").GetString());
        Assert.Equal(JsonValueKind.Null, effective.GetProperty("strategyDegradedReason").ValueKind);
        Assert.Equal(20, effective.GetProperty("topKPerBackend").GetInt32());
        Assert.Equal(5, effective.GetProperty("finalTopK").GetInt32());
        Assert.Equal(JsonValueKind.Null, effective.GetProperty("minScore").ValueKind);
        Assert.False(effective.GetProperty("enableCrossEncoderRerank").GetBoolean());
        Assert.Equal(1000, effective.GetProperty("autoInjectTokenBudget").GetInt32());
        Assert.Equal(60, effective.GetProperty("rrfK").GetInt32());
        Assert.Equal(20, effective.GetProperty("rerankCandidates").GetInt32());
        Assert.Equal(0.6, effective.GetProperty("tierWeights").GetProperty("vector").GetDouble());
    }

    [Fact]
    public async Task TheHostFacts_AreReported_GraphRecallClientsStrategiesAndLimits()
    {
        var f = new Fixture(
            [MemoryRankingStrategyKind.ScoreMerge, MemoryRankingStrategyKind.WeightedFusion],
            graphRecall: false,
            "zeta", "Alpha");

        var body = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct));

        Assert.False(body.GetProperty("graphRecall").GetProperty("enabled").GetBoolean());
        Assert.Equal(["Alpha", "zeta"], body.GetProperty("rerankClients").EnumerateArray().Select(e => e.GetString()).ToArray());
        var strategies = body.GetProperty("strategies").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(5, strategies.Count);
        Assert.True(strategies["ScoreMerge"].GetProperty("registered").GetBoolean());
        Assert.True(strategies["WeightedFusion"].GetProperty("registered").GetBoolean());
        Assert.False(strategies["ReciprocalRankFusion"].GetProperty("registered").GetBoolean());
        Assert.Equal("WeightedFusion", strategies["ReciprocalRankFusion"].GetProperty("runs").GetString());
        Assert.Equal("ranker_not_registered", strategies["ReciprocalRankFusion"].GetProperty("degradedReason").GetString());
        var limits = body.GetProperty("limits");
        Assert.Equal(MemoryRetrievalLimits.MaxTopKPerBackend, limits.GetProperty("maxTopKPerBackend").GetInt32());
        Assert.Equal(MemoryRetrievalLimits.MaxFinalTopK, limits.GetProperty("maxFinalTopK").GetInt32());
        Assert.Equal(MemoryRetrievalLimits.MaxRerankCandidates, limits.GetProperty("maxRerankCandidates").GetInt32());
        Assert.Equal(MemoryRetrievalLimits.MaxAutoInjectTokenBudget, limits.GetProperty("maxAutoInjectTokenBudget").GetInt32());
    }

    [Fact]
    public async Task GraphBoosted_WithoutTheGraphRecall_RunsAsScoreMerge_AndTheScreenCanWarn()
    {
        var f = new Fixture(AllStrategies, graphRecall: false);

        var saved = Body(await f.Controller.UpdateMemoryRankingPolicy(null, Save(MemoryRankingStrategyKind.GraphBoosted), Ct));
        var read = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct));

        foreach (var body in new[] { saved, read })
        {
            var effective = body.GetProperty("effective");
            Assert.Equal("tenant", effective.GetProperty("source").GetString());
            Assert.Equal("GraphBoosted", effective.GetProperty("strategy").GetString());
            Assert.Equal("ScoreMerge", effective.GetProperty("resolvedStrategy").GetString());
            Assert.Equal("graph_recall_disabled", effective.GetProperty("strategyDegradedReason").GetString());
            Assert.False(body.GetProperty("graphRecall").GetProperty("enabled").GetBoolean());
        }
    }

    [Fact]
    public async Task GraphBoosted_WithTheGraphRecall_RunsAsAsked()
    {
        var f = new Fixture(AllStrategies, graphRecall: true);
        await f.Controller.UpdateMemoryRankingPolicy(null, Save(MemoryRankingStrategyKind.GraphBoosted), Ct);

        var body = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct));

        var effective = body.GetProperty("effective");
        Assert.Equal("GraphBoosted", effective.GetProperty("resolvedStrategy").GetString());
        Assert.Equal(JsonValueKind.Null, effective.GetProperty("strategyDegradedReason").ValueKind);
        Assert.True(body.GetProperty("graphRecall").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task AStrategyWithoutARanker_IsReportedAsDegraded_WhateverThePolicyAsks()
    {
        var f = new Fixture([MemoryRankingStrategyKind.ScoreMerge], graphRecall: false);
        await f.Controller.UpdateMemoryRankingPolicy(null, Save(MemoryRankingStrategyKind.ReciprocalRankFusion), Ct);

        var effective = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct)).GetProperty("effective");

        Assert.Equal("ScoreMerge", effective.GetProperty("resolvedStrategy").GetString());
        Assert.Equal("ranker_not_registered", effective.GetProperty("strategyDegradedReason").GetString());
    }

    [Fact]
    public async Task TheRerankWindow_IsNeverSmallerThanTheCut_AndAnUnknownClientIsFlagged()
    {
        var f = new Fixture(AllStrategies, false, "gpt-reranker");
        await f.Controller.UpdateMemoryRankingPolicy(
            null,
            Save(MemoryRankingStrategyKind.ScoreMerge, finalTopK: 15, minScore: 0.25, rerank: true, rerankModelId: "gpt-reranker", rerankCandidates: 5),
            Ct);

        var known = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct)).GetProperty("effective");
        Assert.True(known.GetProperty("enableCrossEncoderRerank").GetBoolean());
        Assert.Equal("gpt-reranker", known.GetProperty("rerankModelId").GetString());
        Assert.True(known.GetProperty("rerankModelRegistered").GetBoolean());
        Assert.Equal(15, known.GetProperty("rerankCandidates").GetInt32());
        Assert.Equal(0.25, known.GetProperty("minScore").GetDouble());

        // A client that was registered when the policy was saved and is gone now.
        var gone = new Fixture(AllStrategies, false);
        await gone.Rankings.UpsertAsync(
            MemoryRankingPolicy.CreateDefault(Tenant) with { EnableCrossEncoderRerank = true, RerankModelId = "removed-client", UpdatedBy = "admin-1" }, Ct);
        var unknown = Body(await gone.Controller.GetMemoryRankingPolicy(null, Ct)).GetProperty("effective");
        Assert.False(unknown.GetProperty("rerankModelRegistered").GetBoolean());
    }

    [Fact]
    public async Task StoredValuesAboveTheLimits_AreShownClamped_AsTheSearchUsesThem()
    {
        var f = new Fixture(AllStrategies, false);
        await f.Rankings.UpsertAsync(
            MemoryRankingPolicy.CreateDefault(Tenant) with { TopKPerBackend = 500, FinalTopK = 99, UpdatedBy = "admin-1" }, Ct);

        var body = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct));

        Assert.Equal(500, body.GetProperty("topKPerBackend").GetInt32());
        Assert.Equal(MemoryRetrievalLimits.MaxTopKPerBackend, body.GetProperty("effective").GetProperty("topKPerBackend").GetInt32());
        Assert.Equal(MemoryRetrievalLimits.MaxFinalTopK, body.GetProperty("effective").GetProperty("finalTopK").GetInt32());
    }

    [Fact]
    public async Task ReciprocalRankFusion_ShowsEqualDefaultWeights_AndTheOwnWeightsWin()
    {
        var f = new Fixture(AllStrategies, false);
        await f.Controller.UpdateMemoryRankingPolicy(null, Save(MemoryRankingStrategyKind.ReciprocalRankFusion), Ct);

        var weights = Body(await f.Controller.GetMemoryRankingPolicy(null, Ct)).GetProperty("effective").GetProperty("tierWeights");

        Assert.Equal(1.0, weights.GetProperty("vector").GetDouble());
        Assert.Equal(1.0, weights.GetProperty("fulltext").GetDouble());
        Assert.Equal(1.0, weights.GetProperty("graph").GetDouble());

        var own = new Fixture(AllStrategies, false);
        await own.Controller.UpdateMemoryRankingPolicy(
            null,
            Save(MemoryRankingStrategyKind.WeightedFusion) with { TierWeights = new Dictionary<string, double> { ["vector"] = 0.9 } },
            Ct);
        var ownWeights = Body(await own.Controller.GetMemoryRankingPolicy(null, Ct)).GetProperty("effective").GetProperty("tierWeights");
        Assert.Equal(0.9, ownWeights.GetProperty("vector").GetDouble());
        Assert.Equal(0.3, ownWeights.GetProperty("fulltext").GetDouble());
    }

    [Fact]
    public async Task AnAgentRow_IsTheSource_ForThatAgent_AndTheTenantRowForOthers()
    {
        var f = new Fixture(AllStrategies, false);
        var agentId = AgentId.Create();
        await f.Controller.UpdateMemoryRankingPolicy(null, Save(MemoryRankingStrategyKind.ScoreMerge, finalTopK: 3), Ct);
        await f.Controller.UpdateMemoryRankingPolicy(agentId.Value, Save(MemoryRankingStrategyKind.RecencyImportance, finalTopK: 7), Ct);

        var agent = Body(await f.Controller.GetMemoryRankingPolicy(agentId.Value, Ct)).GetProperty("effective");
        var other = Body(await f.Controller.GetMemoryRankingPolicy(Guid.CreateVersion7(), Ct)).GetProperty("effective");

        Assert.Equal("agent", agent.GetProperty("source").GetString());
        Assert.Equal(7, agent.GetProperty("finalTopK").GetInt32());
        Assert.Equal("RecencyImportance", agent.GetProperty("resolvedStrategy").GetString());
        Assert.Equal("tenant", other.GetProperty("source").GetString());
        Assert.Equal(3, other.GetProperty("finalTopK").GetInt32());
    }

    [Fact]
    public async Task ATemplateBoundToTheAgent_WinsOverTheRows_AsItDoesInTheSearch()
    {
        var f = new Fixture(AllStrategies, graphRecall: false);
        var template = MemoryPolicy.CreateDefault(Tenant, "precise") with
        {
            Config = new MemoryConfig
            {
                Strategy = MemoryRankingStrategyKind.GraphBoosted,
                FinalTopK = 9,
                MinScore = 0.4,
                EnableCrossEncoderRerank = true,
                RerankModelId = "any-client"
            }
        };
        await f.Templates.UpsertAsync(template, Ct);
        var agent = AgentDefinitions.CreateDefault("support", "Support agent", memoryPolicyId: template.Id, tenantId: Tenant);
        f.Agents
            .Setup(registry => registry.GetAsync(agent.Id, Tenant, It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(agent);
        await f.Controller.UpdateMemoryRankingPolicy(null, Save(MemoryRankingStrategyKind.ScoreMerge, finalTopK: 3), Ct);

        var body = Body(await f.Controller.GetMemoryRankingPolicy(agent.Id.Value, Ct));

        var effective = body.GetProperty("effective");
        Assert.Equal("template", effective.GetProperty("source").GetString());
        Assert.Equal(template.Id, effective.GetProperty("templateId").GetGuid());
        Assert.Equal(9, effective.GetProperty("finalTopK").GetInt32());
        Assert.Equal(0.4, effective.GetProperty("minScore").GetDouble());
        Assert.Equal("GraphBoosted", effective.GetProperty("strategy").GetString());
        Assert.Equal("ScoreMerge", effective.GetProperty("resolvedStrategy").GetString());
        Assert.Equal("graph_recall_disabled", effective.GetProperty("strategyDegradedReason").GetString());
        Assert.False(effective.GetProperty("rerankModelRegistered").GetBoolean());
    }

    [Fact]
    public void TheResolution_MirrorsTheSearch_WhenNoRankerIsRegistered()
    {
        var scoreMerge = MemoryRankingResolution.Resolve(MemoryRankingStrategyKind.ScoreMerge, [], graphRecallEnabled: true);
        var fusion = MemoryRankingResolution.Resolve(MemoryRankingStrategyKind.WeightedFusion, [], graphRecallEnabled: true);

        Assert.False(scoreMerge.Degraded);
        Assert.Equal(MemoryRankingStrategyKind.ScoreMerge, fusion.Resolved);
        Assert.Equal("ranker_not_registered", fusion.DegradedReason);
    }
}
