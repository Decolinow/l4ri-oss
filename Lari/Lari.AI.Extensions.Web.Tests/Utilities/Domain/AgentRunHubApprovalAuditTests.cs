using Lari.AI.Api.Hubs;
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
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

/// <summary>
/// For the SignalR transport: <see cref="AgentRunHub"/> records the same tool approval audit
/// entries as <c>ApprovalsController</c> and publishes the decision as the run event <c>ApprovalDecided</c>. There is no SignalR test host in the repository, so the hub is
/// constructed directly and its <see cref="Hub.Context"/> and <see cref="Hub.Clients"/> are supplied.
/// </summary>
public class AgentRunHubApprovalAuditTests
{
    [Fact]
    public async Task ApproveTool_RecordsAGrantedEntryNamingTheCaller()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var runtime = new Mock<IAgentRuntime>();
        var audit = new InMemorySecurityAuditStore();
        var hub = CreateHub(runtime.Object, runStore, audit, "tenant-1", "user-1");

        await hub.ApproveTool(runId.ToString("D"), "call-1");

        runtime.Verify(
            r => r.ApproveToolAsync(new AgentRunId(runId), It.IsAny<string>(), "call-1", "user-1", It.IsAny<CancellationToken>()),
            Times.Once);
        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.ToolApprovalGranted, entry.Action);
        Assert.Equal("user-1", entry.UserId);
        Assert.Equal("call-1", entry.Identifier);
        Assert.Equal($"Run {runId:N}: tool call call-1 approved.", entry.Detail);
    }

    [Fact]
    public async Task RejectTool_RecordsARejectedEntryNamingTheCaller()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var runtime = new Mock<IAgentRuntime>();
        var audit = new InMemorySecurityAuditStore();
        var hub = CreateHub(runtime.Object, runStore, audit, "tenant-1", "user-1");

        await hub.RejectTool(runId.ToString("D"), "call-2", "not allowed");

        runtime.Verify(
            r => r.RejectToolAsync(new AgentRunId(runId), It.IsAny<string>(), "call-2", "not allowed", "user-1", It.IsAny<CancellationToken>()),
            Times.Once);
        var entry = Assert.Single(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
        Assert.Equal(SecurityAuditAction.ToolApprovalRejected, entry.Action);
        Assert.Equal("user-1", entry.UserId);
        Assert.Equal("call-2", entry.Identifier);
    }

    [Fact]
    public async Task ApproveTool_RuntimeRefusesTheDecision_RecordsNoAuditAndSurfacesTheError()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.ApproveToolAsync(
                It.IsAny<AgentRunId>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Run is not waiting for approval."));
        var audit = new InMemorySecurityAuditStore();
        var hub = CreateHub(runtime.Object, runStore, audit, "tenant-1", "user-1");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.ApproveTool(runId.ToString("D"), "call-1"));

        Assert.Empty(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RejectTool_RuntimeRefusesTheDecision_RecordsNoAudit()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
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
        var hub = CreateHub(runtime.Object, runStore, audit, "tenant-1", "user-1");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.RejectTool(runId.ToString("D"), "call-1", null));

        Assert.Empty(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApproveTool_CallerDoesNotOwnTheRun_IsDeniedBeforeRuntimeOrAudit()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var runtime = new Mock<IAgentRuntime>();
        var audit = new InMemorySecurityAuditStore();
        var hub = CreateHub(runtime.Object, runStore, audit, "tenant-1", "user-2");

        await Assert.ThrowsAsync<HubException>(() => hub.ApproveTool(runId.ToString("D"), "call-1"));

        runtime.Verify(
            r => r.ApproveToolAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(await audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApproveTool_WithoutAuditStore_StillApproves()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var runtime = new Mock<IAgentRuntime>();
        var hub = CreateHub(runtime.Object, runStore, audit: null, "tenant-1", "user-1");

        await hub.ApproveTool(runId.ToString("D"), "call-1");

        runtime.Verify(
            r => r.ApproveToolAsync(new AgentRunId(runId), It.IsAny<string>(), "call-1", "user-1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ApproveTool_AnotherPersonsCall_WithoutThePermissionsOfTheTool_IsRefused()
    {
        var runStore = new InMemoryRunStore();
        var runId = Guid.NewGuid();
        await runStore.CreateAsync(new AgentRun(
            new AgentRunId(runId), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForApproval, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            UserId = "user-1",
            ToolCallCheckpoint = new ToolCallCheckpoint([new ToolCallCheckpointEntry("call-1", "publish_post", "{}")], [], WaitingForApprovalCallId: "call-1")
        }, cancellationToken: TestContext.Current.CancellationToken);
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("publish_post", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("publish_post", "desc", []) { RequiredPermissions = ["marketing.write"] });
        var runtime = new Mock<IAgentRuntime>();
        var hub = CreateHub(
            runtime.Object, runStore, audit: null, "tenant-1", "user-2", toolRegistry: registry.Object,
            permission: LariPermissions.RunsManageAll);

        var refused = await Assert.ThrowsAsync<HubException>(() => hub.ApproveTool(runId.ToString("D"), "call-1"));

        Assert.Contains("permissions this action needs", refused.Message);
        Assert.Empty(runtime.Invocations);
    }

    [Fact]
    public async Task SubscribeRun_CallerDoesNotOwnTheRun_IsDenied()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var hub = CreateHub(
            Mock.Of<IAgentRuntime>(),
            runStore,
            audit: null,
            tenantId: "tenant-1",
            userId: "user-2");

        await Assert.ThrowsAsync<HubException>(() => hub.SubscribeRun(runId));
    }

    [Fact]
    public async Task ApproveTool_PublishesApprovalDecided()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var bus = new InMemoryRunEventBus();
        var hub = CreateHub(
            Mock.Of<IAgentRuntime>(), runStore, audit: null, "tenant-1", "user-1",
            eventBus: bus, decisionNotifier: new ApprovalDecisionNotifier(bus));

        await hub.ApproveTool(runId.ToString("D"), "call-1");

        var published = Assert.Single(await ReadPublishedAsync(bus, new AgentRunId(runId)));
        Assert.Equal(AgentRunEventType.ApprovalDecided, published.Type);
        Assert.Equal(new AgentRunId(runId), published.RunId);
        Assert.Equal("tenant-1", published.TenantId);
        var data = JsonSerializer.SerializeToElement(published.Data);
        Assert.Equal("call-1", data.GetProperty("toolCallId").GetString());
        Assert.Equal("approved", data.GetProperty("decision").GetString());
        Assert.Equal("user-1", data.GetProperty("decidedBy").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("reason").ValueKind);
    }

    [Fact]
    public async Task RejectTool_PublishesApprovalDecidedWithTheReason()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var bus = new InMemoryRunEventBus();
        var hub = CreateHub(
            Mock.Of<IAgentRuntime>(), runStore, audit: null, "tenant-1", "user-1",
            eventBus: bus, decisionNotifier: new ApprovalDecisionNotifier(bus));

        await hub.RejectTool(runId.ToString("D"), "call-2", "not allowed");

        var published = Assert.Single(await ReadPublishedAsync(bus, new AgentRunId(runId)));
        Assert.Equal(AgentRunEventType.ApprovalDecided, published.Type);
        var data = JsonSerializer.SerializeToElement(published.Data);
        Assert.Equal("call-2", data.GetProperty("toolCallId").GetString());
        Assert.Equal("rejected", data.GetProperty("decision").GetString());
        Assert.Equal("not allowed", data.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ApproveTool_NumbersTheDecisionAboveTheRunsEvents_AndTheNextEventOfTheResumeIsHigher()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var agentRunId = new AgentRunId(runId);
        var bus = new InMemoryRunEventBus();
        var eventStore = new InMemoryAgentRunEventStore();
        var ledger = new RunSequenceLedger();
        var allocator = new LocalRunEventSequenceAllocator(ledger);
        // The run is paused on its own event 7 (the history is the floor), as after a tool call that asks for approval.
        await eventStore.AppendAsync(
            new AgentRunEvent(AgentRunEventType.ApprovalRequested, "waiting", DateTimeOffset.UtcNow) { RunId = agentRunId, Sequence = 7 },
            TestContext.Current.CancellationToken);
        var hub = CreateHub(
            Mock.Of<IAgentRuntime>(), runStore, audit: null, "tenant-1", "user-1",
            eventBus: bus,
            eventStore: eventStore,
            decisionNotifier: new ApprovalDecisionNotifier(bus, eventStore, sequenceAllocator: allocator));

        await hub.ApproveTool(runId.ToString("D"), "call-1");

        var decision = Assert.Single(await ReadPublishedAsync(bus, agentRunId));
        Assert.Equal(8, decision.Sequence);
        Assert.Contains(await eventStore.GetByRunAsync(agentRunId, 0, TestContext.Current.CancellationToken), e => e.Type == AgentRunEventType.ApprovalDecided);
        // The resumed run draws its next number from the same allocator: it cannot reuse the decision's number.
        Assert.Equal(9, await allocator.NextAsync(agentRunId, 0, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApproveTool_TheClientDisconnectsAfterTheDecision_StillPublishesAndResumes()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var bus = new InMemoryRunEventBus();
        using var connection = new CancellationTokenSource();
        var runtime = new Mock<IAgentRuntime>();
        // The decision is recorded, then the connection goes away before the hub publishes and resumes.
        runtime.Setup(r => r.ApproveToolAsync(
                It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => connection.Cancel())
            .Returns(Task.CompletedTask);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(service => service.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => resumed.TrySetResult())
            .Returns(EmptyRunEvents());
        var callerContext = new Mock<HubCallerContext>();
        callerContext.Setup(c => c.ConnectionId).Returns("connection-1");
        callerContext.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(LariClaimTypes.TenantId, "tenant-1"), new Claim(ClaimTypes.NameIdentifier, "user-1")], "TestAuth")));
        callerContext.Setup(c => c.ConnectionAborted).Returns(connection.Token);
        var hub = CreateHub(
            runtime.Object, runStore, audit: null, "tenant-1", "user-1",
            eventBus: bus, orchestrator: orchestrator.Object, context: callerContext.Object,
            decisionNotifier: new ApprovalDecisionNotifier(bus));

        await hub.ApproveTool(runId.ToString("D"), "call-1");

        Assert.True(connection.IsCancellationRequested);
        Assert.Equal(AgentRunEventType.ApprovalDecided, Assert.Single(await ReadPublishedAsync(bus, new AgentRunId(runId))).Type);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ApproveTool_PublishFails_StillApprovesAndResumes()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var bus = new Mock<IRunEventBus>();
        bus.Setup(b => b.GetLastSequenceAsync(It.IsAny<AgentRunId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Redis is down."));
        var runtime = new Mock<IAgentRuntime>();
        var hub = CreateHub(
            runtime.Object, runStore, audit: null, "tenant-1", "user-1",
            decisionNotifier: new ApprovalDecisionNotifier(bus.Object));

        await hub.ApproveTool(runId.ToString("D"), "call-1");

        runtime.Verify(
            r => r.ApproveToolAsync(new AgentRunId(runId), It.IsAny<string>(), "call-1", "user-1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolDecision_ResumesWithCapturedTenantAfterHubContextEnds_AndSendsNothingToTheCaller(bool reject)
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var requestContextEnded = false;
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(LariClaimTypes.TenantId, "tenant-1"),
            new Claim(ClaimTypes.NameIdentifier, "user-1")
        ],
        "TestAuth"));
        var callerContext = new Mock<HubCallerContext>();
        callerContext.Setup(context => context.ConnectionId).Returns("connection-1");
        callerContext.Setup(context => context.User).Returns(() =>
        {
            if (requestContextEnded)
            {
                throw new ObjectDisposedException(nameof(HubCallerContext));
            }

            return principal;
        });
        callerContext.Setup(context => context.ConnectionAborted).Returns(CancellationToken.None);

        // The decision is a run event now: the hub sends nothing to its clients (no group message any more).
        var clients = new Mock<IHubCallerClients>(MockBehavior.Strict);

        var resumeTenant = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(service => service.ProcessRunAsync(
                new AgentRunId(runId),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback<AgentRunId, string, CancellationToken>((_, tenantId, _) => resumeTenant.TrySetResult(tenantId))
            .Returns(EmptyRunEvents());
        // The publish of the decision is the last thing the hub does with its request context; the resume must not need it.
        var publishedEvents = new List<AgentRunEvent>();
        var bus = new Mock<IRunEventBus>();
        bus.Setup(b => b.GetLastSequenceAsync(It.IsAny<AgentRunId>(), It.IsAny<CancellationToken>())).Returns(ValueTask.FromResult(0L));
        bus.Setup(b => b.PublishAsync(It.IsAny<AgentRunEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentRunEvent, CancellationToken>((runEvent, _) =>
            {
                publishedEvents.Add(runEvent);
                requestContextEnded = true;
            })
            .Returns(ValueTask.CompletedTask);
        var runtime = new Mock<IAgentRuntime>();

        var hub = CreateHub(
            runtime.Object,
            runStore,
            audit: null,
            tenantId: "tenant-1",
            userId: "user-1",
            eventBus: bus.Object,
            orchestrator: orchestrator.Object,
            clients: clients.Object,
            context: callerContext.Object,
            decisionNotifier: new ApprovalDecisionNotifier(bus.Object));

        // The caller's context is read before the decision; afterwards it is gone, as when the hub invocation has returned.
        if (reject)
        {
            await hub.RejectTool(runId.ToString("D"), "call-1");
        }
        else
        {
            await hub.ApproveTool(runId.ToString("D"), "call-1");
        }

        Assert.Equal("tenant-1", await resumeTenant.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken));
        Assert.Equal(AgentRunEventType.ApprovalDecided, Assert.Single(publishedEvents).Type);
    }

    [Fact]
    public async Task ApproveTool_PrivilegedCall_WithoutThePrivilegedPermission_IsRefused()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        await runStore.SetToolCallCheckpointAsync(
            new AgentRunId(runId),
            new ToolCallCheckpoint(
                [new ToolCallCheckpointEntry("call-1", "CardBlock", "{}")],
                [],
                WaitingForApprovalCallId: "call-1"),
            TestContext.Current.CancellationToken);
        var descriptor = new ToolDescriptor("CardBlock", "Blocks a card", []) { Risk = ToolRisk.Privileged };
        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(r => r.GetDescriptorAsync("CardBlock", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(descriptor));
        var runtime = new Mock<IAgentRuntime>();
        var hub = CreateHub(runtime.Object, runStore, null, "tenant-1", "user-1", toolRegistry: toolRegistry.Object);

        await Assert.ThrowsAsync<HubException>(() => hub.ApproveTool(runId.ToString("D"), "call-1"));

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
    public async Task ResumeRun_RunIsNotWaitingForApproval_IsRefusedAndNothingStarts()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1", AgentRunState.Completed);
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        var hub = CreateHub(Mock.Of<IAgentRuntime>(), runStore, null, "tenant-1", "user-1", orchestrator: orchestrator.Object);

        await Assert.ThrowsAsync<HubException>(() => hub.ResumeRun(runId.ToString("D")));

        orchestrator.Verify(
            service => service.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ResumeRun_RunIsWaitingForApproval_StartsTheContinuation()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, "tenant-1", owner: "user-1");
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(service => service.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => resumed.TrySetResult())
            .Returns(EmptyRunEvents());
        var hub = CreateHub(Mock.Of<IAgentRuntime>(), runStore, null, "tenant-1", "user-1", orchestrator: orchestrator.Object);

        await hub.ResumeRun(runId.ToString("D"));

        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private static async Task<Guid> CreateRunAsync(
        InMemoryRunStore runStore,
        string tenantId,
        string owner,
        AgentRunState state = AgentRunState.WaitingForApproval)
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

    private static AgentRunHub CreateHub(
        IAgentRuntime runtime,
        IRunStore runStore,
        ISecurityAuditStore? audit,
        string tenantId,
        string userId,
        IAgentRunEventStore? eventStore = null,
        IRunEventBus? eventBus = null,
        IAgentRunOrchestrator? orchestrator = null,
        IHubCallerClients? clients = null,
        HubCallerContext? context = null,
        IToolRegistry? toolRegistry = null,
        ApprovalDecisionNotifier? decisionNotifier = null,
        string? permission = null)
    {
        var claims = new List<Claim>
        {
            new(LariClaimTypes.TenantId, tenantId),
            new(ClaimTypes.NameIdentifier, userId)
        };

        if (permission is not null) claims.Add(new Claim(LariClaimTypes.Permission, permission));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        var callerContext = new Mock<HubCallerContext>();
        callerContext.Setup(c => c.ConnectionId).Returns("connection-1");
        callerContext.Setup(c => c.User).Returns(principal);
        callerContext.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);

        IHubCallerClients hubClients;
        if (clients is null)
        {
            var clientMock = new Mock<IHubCallerClients>();
            clientMock.Setup(c => c.Group(It.IsAny<string>())).Returns(Mock.Of<IClientProxy>());
            hubClients = clientMock.Object;
        }
        else
        {
            hubClients = clients;
        }

        return new AgentRunHub(
            runtime,
            orchestrator ?? Mock.Of<IAgentRunOrchestrator>(),
            eventBus ?? Mock.Of<IRunEventBus>(),
            eventStore ?? Mock.Of<IAgentRunEventStore>(),
            runStore,
            NullLogger<AgentRunHub>.Instance,
            audit,
            toolRegistry,
            decisionNotifier)
        {
            Context = context ?? callerContext.Object,
            Clients = hubClients,
            Groups = Mock.Of<IGroupManager>()
        };
    }

    private static async Task<IReadOnlyList<AgentRunEvent>> ReadPublishedAsync(InMemoryRunEventBus bus, AgentRunId runId)
    {
        var events = new List<AgentRunEvent>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        window.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            await foreach (var runEvent in bus.SubscribeAsync(runId, 0, window.Token))
            {
                events.Add(runEvent);
            }
        }
        catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            // The window closed: the history was replayed and nothing else is pending.
        }

        return events;
    }

    private static async IAsyncEnumerable<AgentRunEvent> EmptyRunEvents()
    {
        await Task.Yield();
        yield break;
    }
}
