using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class RagPoliciesAdminControllerValidationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HybridSearchConfig AllSourcesOff = new()
    {
        VectorEnabled = false,
        KeywordEnabled = false,
        GraphEnabled = false
    };

    [Fact]
    public async Task Create_WithEverySearchSourceDisabled_AnswersBadRequest()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);

        var result = await controller.Create(new SaveRagPolicyRequest("Off", HybridSearch: AllSourcesOff), Ct);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(
            "Enable at least one search source.",
            JsonSerializer.SerializeToElement(badRequest.Value).GetProperty("message").GetString());
        Assert.Empty(await store.ListAsync("tenant-a", Ct));
    }

    [Fact]
    public async Task Update_WithEverySearchSourceDisabled_AnswersBadRequestAndKeepsThePolicy()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);
        var created = Assert.IsType<CreatedAtActionResult>(
            await controller.Create(new SaveRagPolicyRequest("On", HybridSearch: new HybridSearchConfig { KeywordEnabled = true }), Ct));
        var policy = Assert.IsType<RagPolicy>(created.Value);

        var result = await controller.Update(policy.Id, new SaveRagPolicyRequest("On", HybridSearch: AllSourcesOff), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        var stored = await store.GetAsync(policy.Id, "tenant-a", Ct);
        Assert.True(stored!.HybridSearch.KeywordEnabled);
    }

    [Fact]
    public async Task Create_WithADuplicateNameIgnoringCase_AnswersConflictAndKeepsOnePolicy()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);
        Assert.IsType<CreatedAtActionResult>(await controller.Create(new SaveRagPolicyRequest("Balanced"), Ct));

        var result = await controller.Create(new SaveRagPolicyRequest("  balanced "), Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains(
            "already exists",
            JsonSerializer.SerializeToElement(conflict.Value).GetProperty("message").GetString());
        Assert.Single(await store.ListAsync("tenant-a", Ct));
    }

    [Fact]
    public async Task Update_WithTheNameOfAnotherPolicy_AnswersConflictAndKeepsThePolicy()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);
        Assert.IsType<CreatedAtActionResult>(await controller.Create(new SaveRagPolicyRequest("First"), Ct));
        var second = Assert.IsType<RagPolicy>(
            Assert.IsType<CreatedAtActionResult>(await controller.Create(new SaveRagPolicyRequest("Second"), Ct)).Value);

        var result = await controller.Update(second.Id, new SaveRagPolicyRequest("FIRST"), Ct);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Second", (await store.GetAsync(second.Id, "tenant-a", Ct))!.Name);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Create_WithAtLeastOneSearchSource_Succeeds(bool vector, bool keyword, bool graph)
    {
        var controller = CreateController(new InMemoryRagPolicyStore());
        var config = new HybridSearchConfig { VectorEnabled = vector, KeywordEnabled = keyword, GraphEnabled = graph };

        var result = await controller.Create(new SaveRagPolicyRequest($"P-{vector}-{keyword}-{graph}", HybridSearch: config), Ct);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(RagSearchLimits.MaxResultsCeiling + 1)]
    public async Task Create_WithMaxResultsOutsideTheCeiling_AnswersBadRequest(int maxResults)
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);

        var result = await controller.Create(
            new SaveRagPolicyRequest("Wide", HybridSearch: new HybridSearchConfig { MaxResults = maxResults }), Ct);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(
            "between 1 and 20",
            JsonSerializer.SerializeToElement(badRequest.Value).GetProperty("message").GetString());
        Assert.Empty(await store.ListAsync("tenant-a", Ct));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task Create_WithANonFiniteFloor_AnswersBadRequest(double minScore)
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);

        var result = await controller.Create(
            new SaveRagPolicyRequest("Floor", HybridSearch: new HybridSearchConfig { MinScore = minScore }), Ct);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(
            "MinScore",
            JsonSerializer.SerializeToElement(badRequest.Value).GetProperty("message").GetString());
        Assert.Empty(await store.ListAsync("tenant-a", Ct));
    }

    [Fact]
    public async Task Create_WithAFloor_StoresItAndTheStoredPolicyKeepsIt()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);

        var result = await controller.Create(
            new SaveRagPolicyRequest("Floor", HybridSearch: new HybridSearchConfig { MinScore = 0.4 }), Ct);

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(0.4, Assert.Single(await store.ListAsync("tenant-a", Ct)).HybridSearch.MinScore);
    }

    [Fact]
    public async Task Create_WithMaxResultsAtTheCeiling_Succeeds()
    {
        var controller = CreateController(new InMemoryRagPolicyStore());

        var result = await controller.Create(
            new SaveRagPolicyRequest("Max", HybridSearch: new HybridSearchConfig { MaxResults = RagSearchLimits.MaxResultsCeiling }), Ct);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Fact]
    public async Task Create_ChatModelRerankerWithAnUnknownModelId_AnswersBadRequestListingTheRegisteredNames()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store, new NamesOnlyChatClientProvider("openai", "anthropic"));

        var result = await controller.Create(
            new SaveRagPolicyRequest("Rerank", HybridSearch: ChatModelReranker("gpt-4o-mini")), Ct);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var message = JsonSerializer.SerializeToElement(badRequest.Value).GetProperty("message").GetString();
        Assert.Contains("'gpt-4o-mini'", message);
        Assert.Contains("openai, anthropic", message);
        Assert.Empty(await store.ListAsync("tenant-a", Ct));
    }

    [Theory]
    [InlineData("openai", RerankerKind.ChatModel)]
    [InlineData("OpenAI", RerankerKind.ChatModel)]
    [InlineData(null, RerankerKind.ChatModel)]
    [InlineData("whatever", RerankerKind.Heuristic)]
    public async Task Create_WithAKnownEmptyOrIgnoredRerankModelId_Succeeds(string? modelId, RerankerKind kind)
    {
        var controller = CreateController(new InMemoryRagPolicyStore(), new NamesOnlyChatClientProvider("openai"));

        var result = await controller.Create(
            new SaveRagPolicyRequest(
                $"P-{modelId}-{kind}",
                HybridSearch: ChatModelReranker(modelId) with { RerankerKind = kind }),
            Ct);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Fact]
    public async Task Create_WithoutAChatClientProvider_SkipsTheRerankModelCheck()
    {
        var controller = CreateController(new InMemoryRagPolicyStore());

        var result = await controller.Create(
            new SaveRagPolicyRequest("No provider", HybridSearch: ChatModelReranker("anything")), Ct);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Theory]
    [InlineData(500, 500)]
    [InlineData(500, 800)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(500, -1)]
    public async Task Create_WithChunkingThatCoreRejects_AnswersBadRequest(int budget, int overlap)
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);

        var result = await controller.Create(
            new SaveRagPolicyRequest("Bad", Chunking: new ChunkingOptions { MaxTokensPerChunk = budget, OverlapTokens = overlap }),
            Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await store.ListAsync("tenant-a", Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(0.85)]
    public async Task Create_WithPercentileInsideTheClosedRange_Succeeds(double percentile)
    {
        var controller = CreateController(new InMemoryRagPolicyStore());

        var result = await controller.Create(
            new SaveRagPolicyRequest(
                $"P-{percentile}",
                Chunking: new ChunkingOptions { SemanticBreakpointPercentile = percentile }),
            Ct);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    public async Task Create_WithPercentileOutsideTheRange_AnswersBadRequest(double percentile)
    {
        var controller = CreateController(new InMemoryRagPolicyStore());

        var result = await controller.Create(
            new SaveRagPolicyRequest("Out", Chunking: new ChunkingOptions { SemanticBreakpointPercentile = percentile }),
            Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Update_ClearChunking_StoresAPolicyWithoutChunking()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);
        var policy = await CreateWithChunkingAsync(controller);

        var result = await controller.Update(policy.Id, new SaveRagPolicyRequest("P", ClearChunking: true), Ct);

        Assert.IsType<OkObjectResult>(result);
        Assert.Null((await store.GetAsync(policy.Id, "tenant-a", Ct))!.Chunking);
    }

    [Fact]
    public async Task Update_WithoutChunkingAndWithoutTheFlag_KeepsTheStoredChunking()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);
        var policy = await CreateWithChunkingAsync(controller);

        var result = await controller.Update(policy.Id, new SaveRagPolicyRequest("P"), Ct);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(policy.Chunking, (await store.GetAsync(policy.Id, "tenant-a", Ct))!.Chunking);
    }

    [Fact]
    public async Task Update_WithChunkingAndClearChunking_AnswersBadRequestAndKeepsThePolicy()
    {
        var store = new InMemoryRagPolicyStore();
        var controller = CreateController(store);
        var policy = await CreateWithChunkingAsync(controller);

        var result = await controller.Update(
            policy.Id,
            new SaveRagPolicyRequest("P", Chunking: new ChunkingOptions { MaxTokensPerChunk = 10 }, ClearChunking: true),
            Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(policy.Chunking, (await store.GetAsync(policy.Id, "tenant-a", Ct))!.Chunking);
    }

    private static async Task<RagPolicy> CreateWithChunkingAsync(RagPoliciesAdminController controller)
    {
        var created = Assert.IsType<CreatedAtActionResult>(await controller.Create(
            new SaveRagPolicyRequest("P", Chunking: new ChunkingOptions { MaxTokensPerChunk = 300, OverlapTokens = 30 }),
            Ct));
        return Assert.IsType<RagPolicy>(created.Value);
    }

    private static HybridSearchConfig ChatModelReranker(string? modelId) => new()
    {
        RerankerEnabled = true,
        RerankerKind = RerankerKind.ChatModel,
        RerankModelId = modelId
    };

    private sealed class NamesOnlyChatClientProvider(params string[] names) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => null;

        public IReadOnlyList<string> GetRegisteredClientNames() => names;
    }

    private static RagPoliciesAdminController CreateController(
        InMemoryRagPolicyStore store,
        IChatClientProvider? chatClients = null)
    {
        var controller = new RagPoliciesAdminController(store, chatClients);
        var identity = new ClaimsIdentity(
            [new Claim(LariClaimTypes.TenantId, "tenant-a"), new Claim(ClaimTypes.NameIdentifier, "admin")], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }
}
