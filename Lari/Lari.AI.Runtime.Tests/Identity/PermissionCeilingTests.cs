using System.Security.Claims;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

public sealed class PermissionCeilingTests
{
    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void OnlyAPersonalTokenHasACeiling()
    {
        var permission = new Claim(LariClaimTypes.Permission, "marketing.read");
        var token = new Claim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken);

        Assert.Null(PermissionCeilings.FromPrincipal(Principal(permission)));
        Assert.Equal(["marketing.read"], PermissionCeilings.FromPrincipal(Principal(permission, token)));
        Assert.Empty(PermissionCeilings.FromPrincipal(Principal(token))!);
    }

    [Fact]
    public void NarrowingNeverWidens()
    {
        Assert.Null(PermissionCeilings.Narrow(null, null));
        Assert.Equal(["a"], PermissionCeilings.Narrow(["a"], null));
        Assert.Equal(["a"], PermissionCeilings.Narrow(null, ["a"]));
        Assert.Equal(["a"], PermissionCeilings.Narrow(["a", "b"], ["A", "c"]));
    }

    [Fact]
    public async Task ADecisionWithANarrowedToken_NarrowsTheRunAndTheRunsThatDelegatedToIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryRunStore();
        AgentRun New(AgentRunId? parent) => new(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Created, "input", "t", DateTimeOffset.UtcNow) { ParentRunId = parent };
        var root = New(null);
        var child = New(root.Id);
        await store.CreateAsync(root, ct);
        await store.CreateAsync(child, ct);

        Assert.True(await DecisionCeiling.TryApplyAsync(store, child.Id, "t", null, ct));
        Assert.Null((await store.GetAsync(child.Id, "t", ct))!.PermissionCeiling);

        Assert.True(await DecisionCeiling.TryApplyAsync(store, child.Id, "t", ["marketing.read"], ct));
        Assert.Equal(["marketing.read"], (await store.GetAsync(child.Id, "t", ct))!.PermissionCeiling);
        Assert.Equal(["marketing.read"], (await store.GetAsync(root.Id, "t", ct))!.PermissionCeiling);
    }

    [Fact]
    public async Task APermissionOutsideTheCeilingIsDeniedBeforeTheStoredAccessIsRead()
    {
        // With no resolver a call that passes the ceiling is refused for the missing profile, so the message tells which check refused.
        var service = new DefaultAuthorizationService();
        var tool = new ToolDescriptor("send", "send", []) { RequiredPermissions = ["mail.send"] };
        var context = new ToolInvocationContext("id", "send", "{}", AgentRunId.Empty, "t") { UserId = "u" };

        var narrowed = await service.AuthorizeToolAsync(tool, context with { PermissionCeiling = ["marketing.read"] }, TestContext.Current.CancellationToken);
        var covered = await service.AuthorizeToolAsync(tool, context with { PermissionCeiling = ["mail.send"] }, TestContext.Current.CancellationToken);

        Assert.Contains("access token", narrowed.Reason);
        Assert.DoesNotContain("access token", covered.Reason);
    }
}
