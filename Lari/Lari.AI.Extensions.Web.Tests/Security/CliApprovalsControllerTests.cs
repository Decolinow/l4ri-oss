using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Agents.Domain;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Moq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class CliApprovalsControllerTests
{
    private static CliApprovalsController Controller(ICliApprovalStore? store, string tenant, string user, bool admin = false, ToolApprovalOptions? approvalOptions = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        if (admin) claims.AddRange(TestAccess.Administrator());
        return new CliApprovalsController(store, approvalOptions: approvalOptions)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static CliApprovalsController Controller(
        ICliApprovalStore store, IAgentRuntime runtime, IAgentRunOrchestrator orchestrator, InMemoryRunStore runs, string tenant, string user)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        return new CliApprovalsController(store, null, runtime, orchestrator, runs, new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunEventBus())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static async Task<Guid> Pending(ICliApprovalStore store, string tenant, string user) =>
        (await store.RequestAsync(tenant, user, "s", "write_file", Guid.NewGuid().ToString(), "write a.txt", TimeSpan.FromHours(1), CancellationToken.None)).Id;

    [Fact]
    public void ControllerRequiresAnAuthenticatedUser() =>
        Assert.NotNull(typeof(CliApprovalsController).GetCustomAttribute<AuthorizeAttribute>());

    [Fact]
    public async Task AMemberDecidesOnOwnRequestsOnlyAndAnAdministratorOnAnyInTheTenant()
    {
        var store = new InMemoryCliApprovalStore();
        var mine = await Pending(store, "t", "u1");
        var theirs = await Pending(store, "t", "u2");
        var foreign = await Pending(store, "other", "u1");

        var member = Controller(store, "t", "u1");
        Assert.IsType<OkObjectResult>(await member.Approve(mine, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await member.Approve(theirs, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await member.Approve(foreign, CancellationToken.None));

        var admin = Controller(store, "t", "boss", admin: true);
        Assert.IsType<OkObjectResult>(await admin.Reject(theirs, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await admin.Approve(foreign, CancellationToken.None));
    }

    [Fact]
    public async Task WhenTheTenantRequiresASecondPerson_TheRequesterMayRejectButNotApprove()
    {
        var store = new InMemoryCliApprovalStore();
        var id = await Pending(store, "t", "u1");
        var approvals = new ToolApprovalOptions { SecondPersonTenants = ["t"] };

        Assert.IsType<ConflictObjectResult>(await Controller(store, "t", "u1", approvalOptions: approvals).Approve(id, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await Controller(store, "t", "boss", admin: true, approvalOptions: approvals).Approve(id, CancellationToken.None));

        var second = await Pending(store, "t", "u1");
        Assert.IsType<OkObjectResult>(await Controller(store, "t", "u1", approvalOptions: approvals).Reject(second, CancellationToken.None));
    }

    [Fact]
    public async Task ADecisionFindsTheRequestByIdWithoutListing()
    {
        var inner = new InMemoryCliApprovalStore();
        var id = await Pending(inner, "t", "u1");
        var theirs = await Pending(inner, "t", "u2");
        var store = new NoListStore(inner);
        var member = Controller(store, "t", "u1");

        Assert.IsType<NotFoundResult>(await member.Approve(theirs, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await member.Approve(id, CancellationToken.None));
        Assert.Equal(0, store.Lists);
    }

    private sealed class NoListStore(ICliApprovalStore inner) : ICliApprovalStore
    {
        public int Lists { get; private set; }

        public ValueTask<CliApprovalRecord> RequestAsync(string tenantId, string userId, string sessionKey, string operation, string argumentsHash,
            string summary, TimeSpan timeToLive, CancellationToken cancellationToken, Guid? runId = null)
            => inner.RequestAsync(tenantId, userId, sessionKey, operation, argumentsHash, summary, timeToLive, cancellationToken, runId);

        public ValueTask<bool> TryConsumeAsync(string tenantId, string userId, string sessionKey, string operation, string argumentsHash, CancellationToken cancellationToken)
            => inner.TryConsumeAsync(tenantId, userId, sessionKey, operation, argumentsHash, cancellationToken);

        public ValueTask<CliApprovalRecord?> DecideAsync(Guid id, string tenantId, bool approve, string decidedBy, CancellationToken cancellationToken)
            => inner.DecideAsync(id, tenantId, approve, decidedBy, cancellationToken);

        public ValueTask<CliApprovalRecord?> RevokeAsync(Guid id, string tenantId, string revokedBy, CancellationToken cancellationToken)
            => inner.RevokeAsync(id, tenantId, revokedBy, cancellationToken);

        public ValueTask<CliApprovalRecord?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
            => inner.GetAsync(id, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<CliApprovalRecord>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken)
        {
            Lists++;
            return inner.ListAsync(tenantId, userId, cancellationToken);
        }
    }

    [Fact]
    public async Task ADecisionCannotBeRepeatedAndAnApprovalCanBeRevoked()
    {
        var store = new InMemoryCliApprovalStore();
        var id = await Pending(store, "t", "u1");
        var controller = Controller(store, "t", "u1");

        Assert.IsType<OkObjectResult>(await controller.Approve(id, CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.Reject(id, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.Revoke(id, CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.Revoke(id, CancellationToken.None));
        Assert.False(await store.TryConsumeAsync("t", "u1", "s", "write_file", "x", CancellationToken.None));
    }

    [Fact]
    public async Task ApprovingASessionRequestReturnsTheRunRequestThatContinuesIt()
    {
        var store = new InMemoryCliApprovalStore();
        var session = Guid.NewGuid();
        var withSession = (await store.RequestAsync("t", "u1", session.ToString(), "write_file", "h1", "write a.txt", TimeSpan.FromHours(1), CancellationToken.None)).Id;
        var withoutGuid = await Pending(store, "t", "u1");
        var controller = Controller(store, "t", "u1");

        var approved = Assert.IsType<OkObjectResult>(await controller.Approve(withSession, CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.Serialize(approved.Value);
        Assert.Contains(session.ToString(), json);
        Assert.Contains("write a.txt", json);
        Assert.Contains("approved", json);

        // A rejection, or a request whose session is not a Lari chat session, offers nothing to continue.
        Assert.Contains("\"resume\":null", System.Text.Json.JsonSerializer.Serialize(((OkObjectResult)await controller.Approve(withoutGuid, CancellationToken.None)).Value));
        var rejected = await store.RequestAsync("t", "u1", session.ToString(), "write_file", "h2", "write b.txt", TimeSpan.FromHours(1), CancellationToken.None);
        Assert.Contains("\"resume\":null", System.Text.Json.JsonSerializer.Serialize(((OkObjectResult)await controller.Reject(rejected.Id, CancellationToken.None)).Value));
    }

    private static async Task<(Guid ApprovalId, AgentRunId RunId)> WaitingRunAsync(InMemoryCliApprovalStore store, InMemoryRunStore runs, bool waiting)
    {
        var runId = new AgentRunId(Guid.NewGuid());
        var approval = (await store.RequestAsync("t", "u1", Guid.NewGuid().ToString(), "write_file", "h-wait", "write a.txt",
            TimeSpan.FromHours(1), CancellationToken.None, runId.Value)).Id;
        await runs.CreateAsync(new AgentRun(runId, new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Created, "input", "t", DateTimeOffset.UtcNow) { UserId = "u1" }, CancellationToken.None);
        await runs.UpdateStateAsync(runId, AgentRunState.Queued, CancellationToken.None);
        await runs.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None);
        if (waiting)
        {
            await runs.SetToolCallCheckpointAsync(runId, new ToolCallCheckpoint(
                [new ToolCallCheckpointEntry(approval.ToString("D"), "workspace_write_file", "{}")], [],
                WaitingForApprovalCallId: approval.ToString("D"), CliApprovalId: approval, CliPauseCount: 1), CancellationToken.None);
            await runs.UpdateStateAsync(runId, AgentRunState.WaitingForApproval, CancellationToken.None);
        }
        return (approval, runId);
    }

    [Fact]
    public async Task DecidingAnApprovalWhoseRunIsWaitingDecidesOnTheRunAndResumesIt()
    {
        var store = new InMemoryCliApprovalStore();
        var runs = new InMemoryRunStore();
        var (approvalId, runId) = await WaitingRunAsync(store, runs, waiting: true);
        var runtime = new Mock<IAgentRuntime>();
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(o => o.ProcessRunAsync(runId, "t", It.IsAny<CancellationToken>())).Returns(AsyncEnumerable.Empty<AgentRunEvent>());
        var controller = Controller(store, runtime.Object, orchestrator.Object, runs, "t", "u1");

        var approved = Assert.IsType<OkObjectResult>(await controller.Approve(approvalId, CancellationToken.None));

        var json = System.Text.Json.JsonSerializer.Serialize(approved.Value);
        Assert.Contains("\"resumed\":true", json);
        Assert.DoesNotContain("\"resume\":", json);
        runtime.Verify(r => r.ApproveToolAsync(runId, "t", approvalId.ToString("D"), "u1", It.IsAny<CancellationToken>()), Times.Once);

        var (rejectedId, rejectedRun) = await WaitingRunAsync(store, runs, waiting: true);
        var rejected = Assert.IsType<OkObjectResult>(await controller.Reject(rejectedId, CancellationToken.None));
        Assert.Contains("\"resumed\":true", System.Text.Json.JsonSerializer.Serialize(rejected.Value));
        runtime.Verify(r => r.RejectToolAsync(rejectedRun, "t", rejectedId.ToString("D"), null, "u1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnApprovalWithNoWaitingRunKeepsTheLegacyResumeObject()
    {
        var store = new InMemoryCliApprovalStore();
        var runs = new InMemoryRunStore();
        var (approvalId, _) = await WaitingRunAsync(store, runs, waiting: false);
        var runtime = new Mock<IAgentRuntime>();
        var controller = Controller(store, runtime.Object, Mock.Of<IAgentRunOrchestrator>(), runs, "t", "u1");

        var approved = Assert.IsType<OkObjectResult>(await controller.Approve(approvalId, CancellationToken.None));

        var json = System.Text.Json.JsonSerializer.Serialize(approved.Value);
        Assert.Contains("\"resume\":{", json);
        Assert.DoesNotContain("resumed", json);
        runtime.Verify(r => r.ApproveToolAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADecisionThatTheRuntimeRefusesIsAConflict()
    {
        var store = new InMemoryCliApprovalStore();
        var runs = new InMemoryRunStore();
        var (approvalId, _) = await WaitingRunAsync(store, runs, waiting: true);
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.ApproveToolAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The approval expired before it was decided, so the run was ended."));
        var controller = Controller(store, runtime.Object, Mock.Of<IAgentRunOrchestrator>(), runs, "t", "u1");

        Assert.IsType<ConflictObjectResult>(await controller.Approve(approvalId, CancellationToken.None));
    }

    [Fact]
    public async Task ACliApprovalIsNeverAPrivilegedCallSoTheRunOwnerMayApproveItThroughTheRunEndpoints()
    {
        var store = new InMemoryCliApprovalStore();
        var runs = new InMemoryRunStore();
        var (approvalId, runId) = await WaitingRunAsync(store, runs, waiting: true);
        var run = (await runs.GetAsync(runId, "t", CancellationToken.None))!;

        // No registry knows "workspace_write_file", which would make any other unresolved tool privileged.
        Assert.False(await Lari.AI.Api.Security.PrivilegedApprovalPolicy.IsPrivilegedCallAsync(
            Mock.Of<Lari.AI.Core.Tools.Ports.IToolRegistry>(), run, approvalId.ToString("D"), CancellationToken.None));
        Assert.True(await Lari.AI.Api.Security.PrivilegedApprovalPolicy.IsPrivilegedCallAsync(
            Mock.Of<Lari.AI.Core.Tools.Ports.IToolRegistry>(),
            run with { ToolCallCheckpoint = run.ToolCallCheckpoint! with { CliPauseCount = null } }, approvalId.ToString("D"), CancellationToken.None));
    }

    [Fact]
    public async Task WithoutTheCliFeatureTheEndpointsAreNotFound()
    {
        var controller = Controller(null, "t", "u1");
        Assert.IsType<NotFoundResult>(await controller.List(CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.Approve(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ListShowsOnlyTheCallersOwnRequestsUnlessAdministrator()
    {
        var store = new InMemoryCliApprovalStore();
        await Pending(store, "t", "u1");
        await Pending(store, "t", "u2");

        static int Count(IActionResult result) => ((System.Collections.IEnumerable)((OkObjectResult)result).Value!).Cast<object>().Count();
        Assert.Equal(1, Count(await Controller(store, "t", "u1").List(CancellationToken.None)));
        Assert.Equal(2, Count(await Controller(store, "t", "boss", admin: true).List(CancellationToken.None)));
    }
}
