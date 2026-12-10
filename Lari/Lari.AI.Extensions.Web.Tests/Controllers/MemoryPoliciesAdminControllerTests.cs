using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The memory policy template route: the same retrieval rules as the tenant ranking route, and the new retrieval fields round trip.</summary>
public sealed class MemoryPoliciesAdminControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemoryPoliciesAdminController Controller(InMemoryMemoryPolicyTemplateStore store, params string[] chatClients)
    {
        var provider = new Mock<IChatClientProvider>();
        provider.Setup(p => p.GetRegisteredClientNames()).Returns(chatClients);
        return new MemoryPoliciesAdminController(store, provider.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(LariClaimTypes.TenantId, "tenant-a"),
                        new Claim(ClaimTypes.NameIdentifier, "admin-1")
                    ], "test"))
                }
            }
        };
    }

    private static SaveMemoryPolicyRequest Request(MemoryConfigDto config, string name = "policy")
        => new(name, "description", config);

    [Fact]
    public async Task Create_WithADuplicateNameIgnoringCaseAndSpaces_AnswersConflictAndKeepsOnePolicy()
    {
        var store = new InMemoryMemoryPolicyTemplateStore();
        var controller = Controller(store);
        Assert.IsType<CreatedAtActionResult>(await controller.Create(Request(new MemoryConfigDto(), "Balanced"), Ct));

        var result = await controller.Create(Request(new MemoryConfigDto(), "  balanced "), Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains(
            "already exists",
            System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value).GetProperty("message").GetString());
        Assert.Single(await store.ListAsync("tenant-a", Ct));
    }

    [Fact]
    public async Task Update_WithTheNameOfAnotherPolicy_AnswersConflictAndKeepsThePolicy()
    {
        var store = new InMemoryMemoryPolicyTemplateStore();
        var controller = Controller(store);
        Assert.IsType<CreatedAtActionResult>(await controller.Create(Request(new MemoryConfigDto(), "First"), Ct));
        var second = Assert.IsType<MemoryPolicy>(
            Assert.IsType<CreatedAtActionResult>(await controller.Create(Request(new MemoryConfigDto(), "Second"), Ct)).Value);

        var result = await controller.Update(second.Id, Request(new MemoryConfigDto(), "FIRST"), Ct);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Second", (await store.GetAsync(second.Id, "tenant-a", Ct))!.Name);
    }

    [Fact]
    public async Task Update_KeepingItsOwnName_IsNotAConflict()
    {
        var store = new InMemoryMemoryPolicyTemplateStore();
        var controller = Controller(store);
        var created = Assert.IsType<MemoryPolicy>(
            Assert.IsType<CreatedAtActionResult>(await controller.Create(Request(new MemoryConfigDto(), "Balanced"), Ct)).Value);

        Assert.IsType<OkObjectResult>(await controller.Update(created.Id, Request(new MemoryConfigDto(), "BALANCED"), Ct));
    }

    [Fact]
    public async Task ACompleteConfigurationRoundTripsEveryRetrievalField()
    {
        var store = new InMemoryMemoryPolicyTemplateStore();
        var controller = Controller(store, "judge");

        var created = Assert.IsType<CreatedAtActionResult>(await controller.Create(Request(new MemoryConfigDto(
            ActiveTiers: ["FullText", "Vector"],
            Strategy: MemoryRankingStrategyKind.WeightedFusion,
            TopKPerBackend: 40,
            FinalTopK: 12,
            MinScore: 0.3,
            EnableCrossEncoderRerank: true,
            RerankModelId: " judge ",
            AutoInjectIntoContext: true,
            AutoInjectTokenBudget: 2000,
            TierWeights: new Dictionary<string, double> { ["vector"] = 0.8, ["fulltext"] = 0.2 },
            RrfK: 30,
            RerankCandidates: 25,
            AutoInjectUsePreviousMessage: false)), Ct));

        var stored = Assert.IsType<MemoryPolicy>(created.Value).Config;
        Assert.Equal(MemoryRankingStrategyKind.WeightedFusion, stored.Strategy);
        Assert.Equal(40, stored.TopKPerBackend);
        Assert.Equal("judge", stored.RerankModelId);
        Assert.Equal(0.8, stored.TierWeights!["vector"]);
        Assert.Equal(30, stored.RrfK);
        Assert.Equal(25, stored.RerankCandidates);
        Assert.False(stored.AutoInjectUsePreviousMessage);
    }

    [Theory]
    [InlineData("TopKPerBackend", 51, "between 1 and 50")]
    [InlineData("FinalTopK", 21, "between 1 and 20")]
    [InlineData("AutoInjectTokenBudget", 4001, "4000")]
    [InlineData("RrfK", 0, "RrfK")]
    [InlineData("RerankCandidates", 51, "RerankCandidates")]
    public async Task TheLimitsOfTheRankingRouteApplyToTemplatesToo(string field, int value, string expected)
    {
        var controller = Controller(new InMemoryMemoryPolicyTemplateStore());
        var config = field switch
        {
            "TopKPerBackend" => new MemoryConfigDto(TopKPerBackend: value),
            "FinalTopK" => new MemoryConfigDto(FinalTopK: value),
            "AutoInjectTokenBudget" => new MemoryConfigDto(AutoInjectTokenBudget: value),
            "RrfK" => new MemoryConfigDto(RrfK: value),
            _ => new MemoryConfigDto(RerankCandidates: value)
        };

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Create(Request(config), Ct));

        Assert.Contains(expected, result.Value!.ToString());
    }

    [Fact]
    public async Task AnEmptyTierListIsRefused()
    {
        var controller = Controller(new InMemoryMemoryPolicyTemplateStore());

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Create(Request(new MemoryConfigDto(ActiveTiers: [])), Ct));

        Assert.Contains("at least one tier", result.Value!.ToString());
    }

    [Fact]
    public async Task AnUnregisteredRerankModelIsRefusedWithTheRegisteredNames()
    {
        var controller = Controller(new InMemoryMemoryPolicyTemplateStore(), "openai", "anthropic");

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Create(
            Request(new MemoryConfigDto(EnableCrossEncoderRerank: true, RerankModelId: "ghost")), Ct));

        Assert.Contains("ghost", result.Value!.ToString());
        Assert.Contains("openai", result.Value!.ToString());
    }

    [Fact]
    public async Task AnUnknownStrategyNumberIsRefused()
    {
        var controller = Controller(new InMemoryMemoryPolicyTemplateStore());

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Create(
            Request(new MemoryConfigDto(Strategy: (MemoryRankingStrategyKind)42)), Ct));

        Assert.Contains("Unknown ranking strategy", result.Value!.ToString());
    }

    [Fact]
    public async Task BadTierWeightsAreRefused()
    {
        var controller = Controller(new InMemoryMemoryPolicyTemplateStore());

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Create(
            Request(new MemoryConfigDto(TierWeights: new Dictionary<string, double> { ["bm25"] = 0.5 })), Ct));

        Assert.Contains("unknown tier", result.Value!.ToString());
    }
}
