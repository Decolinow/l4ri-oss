using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Extensions.Web.RunHistory;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>A caller limited to a part of the company sees no company figure and nobody else's runs, whatever permissions they hold.</summary>
public sealed class CompanyViewRestrictionTests
{
    private const string Tenant = "t1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Restricted(params string[] users) : ICompanyViewRestriction
    {
        public ValueTask<bool> IsRestrictedAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(users.Contains(userId));
    }

    private sealed class Broken : ICompanyViewRestriction
    {
        public ValueTask<bool> IsRestrictedAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store down");
    }

    private static ControllerContext As(string user)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, Tenant) };
        claims.AddRange(TestAccess.Administrator());
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } };
    }

    [Fact]
    public async Task ARuleThatFails_Fails_AndAnUnnamedCallerIsRestricted()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await CompanyViewRestriction.AppliesAsync([new Broken()], Tenant, "u", Ct));
        Assert.True(await CompanyViewRestriction.AppliesAsync([new Restricted()], Tenant, null, Ct));
        Assert.False(await CompanyViewRestriction.AppliesAsync([], Tenant, null, Ct));
    }

    [Theory]
    [InlineData("member", null)]
    [InlineData("owner", 0.85)]
    public async Task SharedBudgetStatus_GivesARestrictedCallerNoAmountAndNoShare(string user, double? share)
    {
        var budgets = new Mock<IBudgetService>();
        budgets.Setup(service => service.GetStatusAsync(Tenant, user, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BudgetStatus(new LariBudget(Guid.NewGuid(), Tenant, Limit: 1000), 857.3m, false));
        var authorization = new Mock<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        var controller = new BudgetsController(budgets.Object, authorization.Object, [new Restricted("member")]) { ControllerContext = As(user) };
        authorization.Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), It.IsAny<string>()))
            .ReturnsAsync(Microsoft.AspNetCore.Authorization.AuthorizationResult.Failed());

        var json = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.Status(null, Ct)).Value);

        Assert.DoesNotContain("857", json);
        Assert.Contains(share is null ? "\"usagePercentage\":null" : "\"usagePercentage\":0.85", json);
    }

    private static async Task<(InMemoryRunStore Runs, AgentRunId Own, AgentRunId Others)> TwoRunsAsync()
    {
        var runs = new InMemoryRunStore();
        var ids = new[] { AgentRunId.Create(), AgentRunId.Create() };
        foreach (var (id, user) in new[] { (ids[0], "member"), (ids[1], "owner") })
        {
            await runs.CreateAsync(
                new AgentRun(id, AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "request of " + user, Tenant, DateTimeOffset.UtcNow)
                {
                    UserId = user
                },
                Ct);
        }

        return (runs, ids[0], ids[1]);
    }

    [Fact]
    public async Task RunHistoryOfEveryone_ListsOnlyTheOwnRuns_EvenWhenAnotherUserIsAskedFor()
    {
        var (runs, _, _) = await TwoRunsAsync();
        var controller = new AdminRunsController(runs, new InMemoryAgentRegistry([]), restrictions: [new Restricted("member")])
        {
            ControllerContext = As("member")
        };

        foreach (var filters in new[] { new RunHistoryFilters(), new RunHistoryFilters { UserId = "owner" } })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.List(filters, Ct)).Value);
            Assert.Contains("request of member", json);
            Assert.DoesNotContain("request of owner", json);
        }
    }

    [Fact]
    public async Task EventsAndCancel_OfAnotherPersonsRun_AreNotFound()
    {
        var (runs, _, others) = await TwoRunsAsync();
        var controller = new RunsController(
            Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([]), Mock.Of<ISystemSettingsStore>(), runs, new InMemoryRunEventBus(),
            new InMemoryAgentRunEventStore(), new InMemoryChatStore(), new InMemoryRunCancellationStore(), null!, Mock.Of<IAgentRuntime>(),
            NullLogger<RunsController>.Instance, restrictions: [new Restricted("member")])
        {
            ControllerContext = As("member")
        };

        Assert.IsType<NotFoundResult>(await controller.GetEvents(others.Value));
        Assert.IsType<NotFoundResult>(await controller.Cancel(others.Value));
    }
}
