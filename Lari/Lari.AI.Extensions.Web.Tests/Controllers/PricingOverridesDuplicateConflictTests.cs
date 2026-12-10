using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>A second price override for the same provider and model is a 409 Conflict on create and update, like every other duplicate name of the admin API.</summary>
public sealed class PricingOverridesDuplicateConflictTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ControllerContext Context() => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "admin-1")], "test"))
        }
    };

    private static SavePricingOverrideRequest Chat(string provider, string model)
        => new(provider, model, "chat", "USD", "contract",
            new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 1m, ["per_1m_output_tokens"] = 2m });

    private static string Message(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<ConflictObjectResult>(result).Value).GetProperty("message").GetString()!;

    [Fact]
    public async Task Create_WithTheSameProviderAndModelIgnoringCaseAndSpaces_AnswersConflict()
    {
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var controller = new PricingOverridesAdminController(store) { ControllerContext = Context() };
        Assert.IsType<CreatedAtActionResult>(await controller.Create(Chat("openai", "gpt-x"), Ct));

        var result = await controller.Create(Chat("  OpenAI ", " GPT-X"), Ct);

        Assert.Contains("already exists", Message(result));
        Assert.Single(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task Update_WithTheProviderAndModelOfAnotherOverride_AnswersConflict()
    {
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var controller = new PricingOverridesAdminController(store) { ControllerContext = Context() };
        Assert.IsType<CreatedAtActionResult>(await controller.Create(Chat("openai", "first"), Ct));
        var second = Assert.IsType<EmbeddingPricingOverride>(
            Assert.IsType<CreatedAtActionResult>(await controller.Create(Chat("openai", "second"), Ct)).Value);

        var result = await controller.Update(second.Id, Chat("OPENAI", "FIRST"), Ct);

        Assert.Contains("already exists", Message(result));
        Assert.Equal("second", (await store.GetAsync(second.Id, Ct))!.ModelName);
    }

    [Fact]
    public async Task Update_KeepingItsOwnProviderAndModel_IsNotAConflict()
    {
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var controller = new PricingOverridesAdminController(store) { ControllerContext = Context() };
        var created = Assert.IsType<EmbeddingPricingOverride>(
            Assert.IsType<CreatedAtActionResult>(await controller.Create(Chat("openai", "gpt-x"), Ct)).Value);

        Assert.IsType<OkObjectResult>(await controller.Update(created.Id, Chat("OpenAI", "gpt-x"), Ct));
    }

    [Fact]
    public async Task EmbeddingCreate_WithTheSameProviderAndModelIgnoringCase_AnswersConflict()
    {
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var controller = new EmbeddingPricingOverridesAdminController(store) { ControllerContext = Context() };
        Assert.IsType<CreatedAtActionResult>(await controller.Create(new SaveEmbeddingPricingOverrideRequest("openai", "emb", 0.02m), Ct));

        var result = await controller.Create(new SaveEmbeddingPricingOverrideRequest(" OPENAI", "EMB ", 0.03m), Ct);

        Assert.Contains("already exists", Message(result));
        Assert.Single(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task EmbeddingUpdate_WithTheProviderAndModelOfAnotherOverride_AnswersConflict()
    {
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var controller = new EmbeddingPricingOverridesAdminController(store) { ControllerContext = Context() };
        Assert.IsType<CreatedAtActionResult>(await controller.Create(new SaveEmbeddingPricingOverrideRequest("openai", "first", 0.02m), Ct));
        var second = Assert.IsType<EmbeddingPricingOverride>(
            Assert.IsType<CreatedAtActionResult>(await controller.Create(new SaveEmbeddingPricingOverrideRequest("openai", "second", 0.02m), Ct)).Value);

        var result = await controller.Update(second.Id, new SaveEmbeddingPricingOverrideRequest("OPENAI", "FIRST", 0.05m), Ct);

        Assert.Contains("already exists", Message(result));
        Assert.Equal("second", (await store.GetAsync(second.Id, Ct))!.ModelName);
    }
}
