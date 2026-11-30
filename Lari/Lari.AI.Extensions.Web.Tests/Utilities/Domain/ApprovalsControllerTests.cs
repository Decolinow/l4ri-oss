using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public class ApprovalsControllerTests
{
    [Fact]
    public async Task Approve_UnassignedRun_IsDeniedForNonAdministrator()
    {
        // A run with no owner (UserId empty) must not be approvable by just
        // any authenticated tenant member — that would let a non-privileged
        // user approve a Privileged tool call that should require explicit
        // Administrator escalation (spec §7.1).
        var runStore = new InMemoryRunStore();
        var runId = await CreateUnassignedRunAsync(runStore, "tenant-1");
        var runtime = new Mock<IAgentRuntime>();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false);

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<NotFoundResult>(result);
        runtime.Verify(
            r => r.ApproveToolAsync(
                It.IsAny<AgentRunId>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Decision_PublishesApprovalDecidedOnTheRunStream(bool reject)
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", AgentRunState.WaitingForApproval, "user-1");
        var bus = new InMemoryRunEventBus();
        var controller = CreateController(
            Mock.Of<IAgentRuntime>(), runStore, "tenant-1", "user-1", isAdministrator: false,
            eventBus: bus, decisionNotifier: new ApprovalDecisionNotifier(bus));

        var result = reject
            ? await controller.Reject(runId, "call-1", "too risky")
            : await controller.Approve(runId, "call-1");

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, await bus.GetLastSequenceAsync(new AgentRunId(runId), TestContext.Current.CancellationToken));
        using var window = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        window.CancelAfter(TimeSpan.FromSeconds(5));
        await foreach (var runEvent in bus.SubscribeAsync(new AgentRunId(runId), 0, window.Token))
        {
            Assert.Equal(AgentRunEventType.ApprovalDecided, runEvent.Type);
            Assert.Equal(reject ? "rejected" : "approved", System.Text.Json.JsonSerializer.SerializeToElement(runEvent.Data).GetProperty("decision").GetString());
            break;
        }
    }

    [Fact]
    public async Task Approve_UnassignedRun_IsAllowedForAdministrator()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateUnassignedRunAsync(runStore, "tenant-1");
        var runtime = new Mock<IAgentRuntime>();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "admin-1",
            isAdministrator: true);

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<OkObjectResult>(result);
        runtime.Verify(
            r => r.ApproveToolAsync(
                new AgentRunId(runId),
                It.IsAny<string>(),
                "call-1",
                "admin-1",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Approve_RecordsAnAuditEntryNamingTheApprover()
    {
        // a tool approval is traceable to the user who gave it.
        var runStore = new InMemoryRunStore();
        var runId = await CreateUnassignedRunAsync(runStore, "tenant-1");
        var runtime = new Mock<IAgentRuntime>();
        var audit = new InMemorySecurityAuditStore();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "admin-1",
            isAdministrator: true,
            audit: audit);

        await controller.Approve(runId, "call-1");

        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.ToolApprovalGranted, entry.Action);
        Assert.Equal("admin-1", entry.UserId);
        Assert.Equal("call-1", entry.Identifier);
        runtime.Verify(
            r => r.ApproveToolAsync(new AgentRunId(runId), It.IsAny<string>(), "call-1", "admin-1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Decision_RecordsTheToolNameAndRiskOfTheCallInTheAuditEntry(bool approve)
    {
        var runStore = new InMemoryRunStore();
        var runId = Guid.NewGuid();
        await runStore.CreateAsync(new AgentRun(
            new AgentRunId(runId), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForApproval, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            ToolCallCheckpoint = new ToolCallCheckpoint(
                [new ToolCallCheckpointEntry("call-1", "send_email", "{}")], [], WaitingForApprovalCallId: "call-1", CreatedAt: DateTimeOffset.UtcNow)
        }, TestContext.Current.CancellationToken);
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("send_email", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("send_email", "desc", []) { Risk = ToolRisk.Write, RequiresApproval = true });
        var audit = new InMemorySecurityAuditStore();
        var controller = CreateController(
            new Mock<IAgentRuntime>().Object, runStore, tenantId: "tenant-1", userId: "admin-1", isAdministrator: true,
            audit: audit, toolRegistry: registry.Object);

        if (approve) await controller.Approve(runId, "call-1");
        else await controller.Reject(runId, "call-1", reason: "no thanks");

        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.True(ToolApprovalAudit.TryParseDetail(entry.Detail, out _, out var reason, out var tool, out var risk));
        Assert.Equal("send_email", tool);
        Assert.Equal(ToolRisk.Write, risk);
        Assert.Equal(approve ? null : "no thanks", reason);
    }

    [Fact]
    public async Task Reject_RecordsAnAuditEntryNamingTheRejecter()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateUnassignedRunAsync(runStore, "tenant-1");
        var runtime = new Mock<IAgentRuntime>();
        var audit = new InMemorySecurityAuditStore();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "admin-1",
            isAdministrator: true,
            audit: audit);

        var result = await controller.Reject(runId, "call-1", reason: "not allowed");

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.ToolApprovalRejected, entry.Action);
        Assert.Equal("admin-1", entry.UserId);
        Assert.Equal("call-1", entry.Identifier);
        runtime.Verify(
            r => r.RejectToolAsync(new AgentRunId(runId), It.IsAny<string>(), "call-1", "not allowed", "admin-1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(AgentRunState.Created)]
    [InlineData(AgentRunState.Running)]
    [InlineData(AgentRunState.Completed)]
    [InlineData(AgentRunState.Cancelled)]
    public async Task Resume_RunNotWaitingForApproval_ReturnsConflictAndStartsNoProcessing(AgentRunState state)
    {
        // the controller checks the run state before dispatching the background resume, so a
        // run that is not paused is reported to the caller instead of failing unobserved.
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", state, owner: "user-1");
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        var controller = CreateController(
            Mock.Of<IAgentRuntime>(),
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false,
            orchestrator: orchestrator.Object);

        var result = await controller.Resume(runId);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Run is not waiting for approval.", ReadMessage(conflict));
        orchestrator.Verify(
            o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Approve_RuntimeRefusesTheDecision_ReturnsConflictAndRecordsNoAudit()
    {
        // an InvalidOperationException from the runtime (run not waiting, or a stale tool call id)
        // is a 409 with the runtime's message. No decision happened, so no audit entry may be written.
        var runStore = new InMemoryRunStore();
        var runId = await CreateUnassignedRunAsync(runStore, "tenant-1");
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.ApproveToolAsync(
                It.IsAny<AgentRunId>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Tool call 'call-1' is not the call that paused the run."));
        var audit = new InMemorySecurityAuditStore();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "admin-1",
            isAdministrator: true,
            audit: audit);

        var result = await controller.Approve(runId, "call-1");

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Tool call 'call-1' is not the call that paused the run.", ReadMessage(conflict));
        Assert.Empty(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Reject_RuntimeRefusesTheDecision_ReturnsConflictAndRecordsNoAudit()
    {
        // same contract as Approve for rejection.
        var runStore = new InMemoryRunStore();
        var runId = await CreateUnassignedRunAsync(runStore, "tenant-1");
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.RejectToolAsync(
                It.IsAny<AgentRunId>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Run is not waiting for approval."));
        var audit = new InMemorySecurityAuditStore();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "admin-1",
            isAdministrator: true,
            audit: audit);

        var result = await controller.Reject(runId, "call-1", reason: "not allowed");

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Run is not waiting for approval.", ReadMessage(conflict));
        Assert.Empty(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Approve_OwnedRun_IsAllowedForItsOwner()
    {
        var runStore = new InMemoryRunStore();
        var runId = Guid.NewGuid();
        await runStore.CreateAsync(new AgentRun(
            new AgentRunId(runId),
            new AgentId(Guid.NewGuid()),
            new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForApproval,
            "input",
            "tenant-1",
            DateTimeOffset.UtcNow)
        {
            UserId = "user-1"
        }, cancellationToken: TestContext.Current.CancellationToken);
        var runtime = new Mock<IAgentRuntime>();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false);

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Approve_PrivilegedCall_WithoutThePrivilegedPermission_IsForbidden()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreatePausedRunAsync(runStore, "tenant-1", "user-1");
        var runtime = new Mock<IAgentRuntime>();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false,
            toolRegistry: PrivilegedRegistry());

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<ForbidResult>(result);
        runtime.Verify(
            r => r.ApproveToolAsync(
                It.IsAny<AgentRunId>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Approve_PrivilegedCall_WithThePrivilegedPermission_IsAllowed()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreatePausedRunAsync(runStore, "tenant-1", "user-1");
        var runtime = new Mock<IAgentRuntime>();
        var controller = CreateController(
            runtime.Object,
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false,
            toolRegistry: PrivilegedRegistry(),
            permissions: [LariPermissions.ToolsPrivileged]);

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Approve_PrivilegedCall_ByAnAdministratorWithoutThePermission_IsAllowed()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreatePausedRunAsync(runStore, "tenant-1", "user-1");
        var controller = CreateController(
            Mock.Of<IAgentRuntime>(),
            runStore,
            tenantId: "tenant-1",
            userId: "admin-1",
            isAdministrator: true,
            toolRegistry: PrivilegedRegistry());

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Approve_CallWhoseDescriptorDoesNotResolve_IsForbiddenWithoutThePrivilegedPermission()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreatePausedRunAsync(runStore, "tenant-1", "user-1");
        var controller = CreateController(
            Mock.Of<IAgentRuntime>(),
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false,
            toolRegistry: Mock.Of<IToolRegistry>());

        var result = await controller.Approve(runId, "call-1");

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task Reject_PrivilegedCall_DoesNotNeedThePrivilegedPermission()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreatePausedRunAsync(runStore, "tenant-1", "user-1");
        var controller = CreateController(
            Mock.Of<IAgentRuntime>(),
            runStore,
            tenantId: "tenant-1",
            userId: "user-1",
            isAdministrator: false,
            toolRegistry: PrivilegedRegistry());

        var result = await controller.Reject(runId, "call-1", reason: "no");

        Assert.IsType<OkObjectResult>(result);
    }

    private static IToolRegistry PrivilegedRegistry()
    {
        var descriptor = new ToolDescriptor("CardBlock", "Blocks a card", []) { Risk = ToolRisk.Privileged };
        var registry = new Mock<IToolRegistry>();
        registry
            .Setup(r => r.GetDescriptorAsync("CardBlock", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(descriptor));
        return registry.Object;
    }

    private static async Task<Guid> CreatePausedRunAsync(InMemoryRunStore runStore, string tenantId, string owner)
    {
        var runId = await CreateRunAsync(runStore, tenantId, AgentRunState.WaitingForApproval, owner);
        await runStore.SetToolCallCheckpointAsync(
            new AgentRunId(runId),
            new ToolCallCheckpoint(
                [new ToolCallCheckpointEntry("call-1", "CardBlock", "{}")],
                [],
                WaitingForApprovalCallId: "call-1"),
            TestContext.Current.CancellationToken);
        return runId;
    }

    private static async Task<Guid> CreateUnassignedRunAsync(
        InMemoryRunStore runStore,
        string tenantId)
    {
        var runId = Guid.NewGuid();
        await runStore.CreateAsync(new AgentRun(
            new AgentRunId(runId),
            new AgentId(Guid.NewGuid()),
            new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForApproval,
            "input",
            tenantId,
            DateTimeOffset.UtcNow));
        return runId;
    }

    private static async Task<Guid> CreateRunAsync(
        InMemoryRunStore runStore,
        string tenantId,
        AgentRunState state,
        string owner)
    {
        var runId = Guid.NewGuid();
        await runStore.CreateAsync(new AgentRun(
            new AgentRunId(runId),
            new AgentId(Guid.NewGuid()),
            new AgentVersionId(Guid.NewGuid()),
            state,
            "input",
            tenantId,
            DateTimeOffset.UtcNow)
        {
            UserId = owner
        }, cancellationToken: TestContext.Current.CancellationToken);
        return runId;
    }

    private static string? ReadMessage(ObjectResult result)
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(result.Value));
        return document.RootElement.GetProperty("message").GetString();
    }

    private static ApprovalsController CreateController(
        IAgentRuntime runtime,
        IRunStore runStore,
        string tenantId,
        string userId,
        bool isAdministrator,
        ISecurityAuditStore? audit = null,
        IAgentRunOrchestrator? orchestrator = null,
        IToolRegistry? toolRegistry = null,
        string[]? permissions = null,
        IRunEventBus? eventBus = null,
        ApprovalDecisionNotifier? decisionNotifier = null)
    {
        var claims = new List<Claim>
        {
            new(LariClaimTypes.TenantId, tenantId),
            new(ClaimTypes.NameIdentifier, userId)
        };
        if (isAdministrator)
        {
            claims.AddRange(TestAccess.Administrator());
        }

        foreach (var permission in permissions ?? [])
        {
            claims.Add(new Claim(LariClaimTypes.Permission, permission));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));

        return new ApprovalsController(
            runtime,
            orchestrator ?? Mock.Of<IAgentRunOrchestrator>(),
            runStore,
            eventBus ?? Mock.Of<IRunEventBus>(),
            NullLogger<ApprovalsController>.Instance,
            audit,
            toolRegistry,
            decisionNotifier)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            }
        };
    }
}
