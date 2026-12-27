using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class UserMemoryChoicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (UserMemoriesController Controller, CompositeMemoryService Memory) Create()
    {
        var preferences = new InMemoryUserPreferencesStore();
        var memory = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore(), preferences: preferences);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u1"), new(LariClaimTypes.TenantId, "t") };
        var controller = new UserMemoriesController(memory, preferences: preferences)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
        return (controller, memory);
    }

    private static Task<UserMemory> SaveAsync(CompositeMemoryService memory, string session)
        => memory.SaveAsync("t", "u1", new SaveMemoryCommand("fact " + session, session, "r", "general", 3, "because"), cancellationToken: Ct);

    [Fact]
    public async Task APausedMemoryRemembersNothingUntilResumed()
    {
        var (controller, memory) = Create();

        Assert.IsType<OkObjectResult>(await controller.PutChoices(new(true, null, null), Ct));
        var refused = await Assert.ThrowsAsync<LariException>(() => SaveAsync(memory, "s1"));
        Assert.Equal(LariErrorCategory.PolicyDenied, refused.Category);

        await controller.PutChoices(new(false, null, null), Ct);
        await SaveAsync(memory, "s1");
    }

    [Fact]
    public async Task AnExcludedConversationAddsNothing_AndTheOthersStillDo()
    {
        var (controller, memory) = Create();

        await controller.PutChoices(new(null, "s1", true), Ct);

        await Assert.ThrowsAsync<LariException>(() => SaveAsync(memory, "s1"));
        await SaveAsync(memory, "s2");
    }

    [Fact]
    public async Task AConversationIsChangedOnlyByAValidId()
    {
        var (controller, _) = Create();

        Assert.IsType<BadRequestObjectResult>(await controller.PutChoices(new(null, "a.b", true), Ct));
    }
}
