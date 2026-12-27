using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Prompts.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>An update that names the version the editor read is refused when someone else saved in between.</summary>
public sealed class PromptsAndSkillsAdminVersionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ControllerContext Context() => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(LariClaimTypes.TenantId, "tenant-a"),
                new Claim(ClaimTypes.NameIdentifier, "admin-1"),
            ], "test")),
        },
    };

    private static int CurrentVersion(object? value) => JsonSerializer.SerializeToElement(value).GetProperty("currentVersion").GetInt32();

    private static int Version(object? value) => JsonSerializer.SerializeToElement(value).GetProperty("Version").GetInt32();

    [Fact]
    public async Task APromptUpdateWithAStaleVersion_AnswersConflictAndKeepsTheOtherEditorsText()
    {
        var catalog = new InMemoryPromptCatalog();
        var controller = new PromptsAdminController(catalog) { ControllerContext = Context() };
        await controller.Create(new SavePromptRequest("tone", null, null, "version one", null, null), Ct);
        var second = Assert.IsType<OkObjectResult>(await controller.Update("tone", new SavePromptRequest(null, null, null, "version two", null, null, ExpectedVersion: 1), Ct));
        Assert.Equal(2, Version(second.Value));

        var stale = await controller.Update("tone", new SavePromptRequest(null, null, null, "overwrites two", null, null, ExpectedVersion: 1), Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(stale);
        Assert.Equal(2, CurrentVersion(conflict.Value));
        Assert.Equal("version two", (await catalog.GetAsync("tone", "tenant-a", Ct))!.Content);
    }

    [Fact]
    public async Task APromptUpdateWithTheCurrentVersionOrNone_Succeeds()
    {
        var catalog = new InMemoryPromptCatalog();
        var controller = new PromptsAdminController(catalog) { ControllerContext = Context() };
        await controller.Create(new SavePromptRequest("tone", null, null, "v1", null, null), Ct);

        Assert.IsType<OkObjectResult>(await controller.Update("tone", new SavePromptRequest(null, null, null, "v2", null, null, ExpectedVersion: 1), Ct));
        Assert.IsType<OkObjectResult>(await controller.Update("tone", new SavePromptRequest(null, null, null, "v3", null, null), Ct));
        Assert.Equal(3, (await catalog.GetAsync("tone", "tenant-a", Ct))!.Version);
    }

    [Fact]
    public async Task ASkillUpdateWithAStaleVersion_AnswersConflictAndKeepsTheOtherEditorsText()
    {
        var catalog = new InMemorySkillCatalog();
        var controller = new SkillsAdminController(catalog, new Lari.AI.Core.Skills.Markdown.SkillMarkdownCodec()) { ControllerContext = Context() };
        await controller.Create(new SaveSkillRequest("recon", null, "Use when reconciling.", "one", null, null, null), Ct);
        Assert.IsType<OkObjectResult>(await controller.Update("recon", new SaveSkillRequest(null, null, "Use when reconciling.", "two", null, null, null, ExpectedVersion: 1), Ct));

        var stale = await controller.Update("recon", new SaveSkillRequest(null, null, "Use when reconciling.", "overwrites", null, null, null, ExpectedVersion: 1), Ct);

        var conflict = Assert.IsType<ConflictObjectResult>(stale);
        Assert.Equal(2, CurrentVersion(conflict.Value));
        Assert.Equal("two", (await catalog.GetAsync("recon", "tenant-a", Ct))!.Instructions);
    }
}
