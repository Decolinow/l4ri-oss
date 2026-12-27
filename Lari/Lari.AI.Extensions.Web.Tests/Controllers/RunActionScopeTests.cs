using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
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

/// <summary>Managing every run does not allow acting on one the host rules do not let the caller read.</summary>
public sealed class RunActionScopeTests
{
    private const string Tenant = "t1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class OnlyBrandA : IApprovalAccessCheck
    {
        public ValueTask<bool> MayApproveAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(request.Context.BrandId == "a");
    }

    private static ControllerContext Manager()
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "manager"), new(LariClaimTypes.TenantId, Tenant) };
        claims.AddRange(TestAccess.Administrator());
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } };
    }

    private static async Task<(InMemoryRunStore Runs, AgentRunId Id)> WaitingAsync(string brand)
    {
        var runs = new InMemoryRunStore();
        var id = AgentRunId.Create();
        await runs.CreateAsync(
            new AgentRun(id, AgentId.Create(), AgentVersionId.Create(), AgentRunState.WaitingForApproval, "hi", Tenant, DateTimeOffset.UtcNow)
            {
                UserId = "owner",
                BrandId = brand,
                ToolCallCheckpoint = new ToolCallCheckpoint(
                    [new ToolCallCheckpointEntry("c1", "publish_post", "{}")], [], WaitingForApprovalCallId: "c1", CreatedAt: DateTimeOffset.UtcNow)
            },
            Ct);
        return (runs, id);
    }

    [Fact]
    public async Task ApproveRejectAndResume_OfAnOutOfReachRun_AreNotFound_AndNothingChanges()
    {
        var (runs, id) = await WaitingAsync("b");
        var runtime = new Mock<IAgentRuntime>(MockBehavior.Strict);
        var controller = new ApprovalsController(
            runtime.Object, Mock.Of<IAgentRunOrchestrator>(), runs, new InMemoryRunEventBus(), NullLogger<ApprovalsController>.Instance,
            accessChecks: [new OnlyBrandA()], eventStore: new InMemoryAgentRunEventStore())
        {
            ControllerContext = Manager()
        };

        Assert.IsType<NotFoundResult>(await controller.Approve(id.Value, "c1"));
        Assert.IsType<NotFoundResult>(await controller.Reject(id.Value, "c1", null));
        Assert.IsType<NotFoundResult>(await controller.Resume(id.Value));
        var run = await runs.GetAsync(id, Tenant, Ct);
        Assert.Equal(AgentRunState.WaitingForApproval, run!.State);
        Assert.Null(run.ToolCallCheckpoint!.ApprovalGranted);
    }

    [Fact]
    public async Task Cancel_OfAnOutOfReachRun_IsNotFound_AndNothingChanges()
    {
        var (runs, id) = await WaitingAsync("b");
        var runtime = new Mock<IAgentRuntime>(MockBehavior.Strict);
        var cancellations = new InMemoryRunCancellationStore();
        var controller = new RunsController(
            Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([]), Mock.Of<ISystemSettingsStore>(), runs, new InMemoryRunEventBus(),
            new InMemoryAgentRunEventStore(), new InMemoryChatStore(), cancellations, null!, runtime.Object,
            NullLogger<RunsController>.Instance, accessChecks: [new OnlyBrandA()])
        {
            ControllerContext = Manager()
        };

        Assert.IsType<NotFoundResult>(await controller.Cancel(id.Value));
        Assert.False(await cancellations.IsCancellationRequestedAsync(id, Ct));
        Assert.Equal(AgentRunState.WaitingForApproval, (await runs.GetAsync(id, Tenant, Ct))!.State);
    }
}
