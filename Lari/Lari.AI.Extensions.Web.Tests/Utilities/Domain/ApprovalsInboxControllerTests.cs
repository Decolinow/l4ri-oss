using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public sealed class ApprovalsInboxControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ApprovalsInboxController Controller(
        InMemoryRunStore runs, string tenant, string user, bool admin = false, bool privileged = false,
        IToolRegistry? tools = null, InMemorySecurityAuditStore? audit = null, IAgentRunEventStore? events = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        if (admin) claims.AddRange(TestAccess.Administrator());
        if (privileged) claims.Add(new Claim(LariClaimTypes.Permission, LariPermissions.ToolsPrivileged));
        var agents = new Mock<IAgentRegistry>();
        agents.Setup(a => a.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentDefinition { Id = new AgentId(Guid.NewGuid()), VersionId = new AgentVersionId(Guid.NewGuid()), Name = "Support agent", Description = "d", TenantId = tenant });
        return new ApprovalsInboxController(runs, agents.Object, events, tools, null, audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static async Task<Guid> WaitingRunAsync(
        InMemoryRunStore runs, string tenant, string owner, string tool = "send_email", string args = "{}", string callId = "call-1")
    {
        var id = Guid.NewGuid();
        await runs.CreateAsync(
            new AgentRun(new AgentRunId(id), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
                AgentRunState.WaitingForApproval, "do it", tenant, DateTimeOffset.UtcNow)
            {
                UserId = owner,
                ToolCallCheckpoint = new ToolCallCheckpoint(
                    [new ToolCallCheckpointEntry(callId, tool, args)], [], WaitingForApprovalCallId: callId, CreatedAt: DateTimeOffset.UtcNow)
            },
            Ct);
        return id;
    }

    private static IToolRegistry Registry(string tool, ToolRisk risk)
    {
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync(tool, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor(tool, "desc", []) { Risk = risk, RequiresApproval = true });
        return registry.Object;
    }

    private static JsonElement Json(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonSerializer.SerializeToElement(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    [Fact]
    public void ControllerRequiresAnAuthenticatedUser() =>
        Assert.NotNull(typeof(ApprovalsInboxController).GetCustomAttribute<AuthorizeAttribute>());

    [Fact]
    public async Task Pending_AdministratorSeesTheTenantsRuns_AndNeverAnotherTenants()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1");
        await WaitingRunAsync(runs, "t1", "u2");
        await WaitingRunAsync(runs, "t2", "u1");

        var body = Json(await Controller(runs, "t1", "admin", admin: true).Pending(null, null, null, 25, 0, Ct));

        Assert.Equal(2, body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Pending_MemberSeesOnlyTheirOwnRuns()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1");
        await WaitingRunAsync(runs, "t1", "u2");

        var body = Json(await Controller(runs, "t1", "u1").Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal("u1", item.GetProperty("requestedBy").GetString());
        Assert.Equal("Support agent", item.GetProperty("agentName").GetString());
    }

    [Fact]
    public async Task Pending_IgnoresRunsThatAreNotWaiting()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1");
        await runs.CreateAsync(
            new AgentRun(new AgentRunId(Guid.NewGuid()), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
                AgentRunState.Running, "x", "t1", DateTimeOffset.UtcNow) { UserId = "u1" }, Ct);

        var body = Json(await Controller(runs, "t1", "u1").Pending(null, null, null, 25, 0, Ct));

        Assert.Equal(1, body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Pending_DoesNotListACallThatWasAlreadyDecided_WhileTheRunHasNotResumedYet()
    {
        var runs = new InMemoryRunStore();
        var runId = await WaitingRunAsync(runs, "t1", "u1");
        await runs.TryDecideToolCallAsync(new AgentRunId(runId), "t1", "call-1", approved: true, cancellationToken: Ct);
        var other = await WaitingRunAsync(runs, "t1", "u1", callId: "call-2");

        var body = Json(await Controller(runs, "t1", "u1").Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(other, item.GetProperty("runId").GetGuid());
    }

    [Fact]
    public async Task History_SkipsDecisionsAuditedByTheCliApprovalEndpoint_WhichHaveNoRunToShow()
    {
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", "u1", Guid.NewGuid(), "cli-approval", Ct);
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", "u1", Guid.NewGuid(), "call-1", Ct);

        var body = Json(await Controller(new InMemoryRunStore(), "t1", "u1", audit: audit).History(null, null, null, null, null, null, 25, 0, Ct));

        Assert.Equal(1, body.GetProperty("total").GetInt32());
        Assert.Equal("call-1", body.GetProperty("items")[0].GetProperty("toolCallId").GetString());
    }

    [Fact]
    public async Task Pending_ReportsRiskAndWhetherTheCallerMayApprovePrivileged()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "wipe_disk");
        var registry = Registry("wipe_disk", ToolRisk.Privileged);

        var member = Json(await Controller(runs, "t1", "u1", tools: registry).Pending(null, null, null, 25, 0, Ct));
        var holder = Json(await Controller(runs, "t1", "u2", admin: true, privileged: true, tools: registry).Pending(null, null, null, 25, 0, Ct));

        var memberItem = member.GetProperty("items")[0];
        Assert.Equal("Privileged", memberItem.GetProperty("risk").GetString());
        Assert.True(memberItem.GetProperty("requiresPrivilege").GetBoolean());
        Assert.False(memberItem.GetProperty("canApprove").GetBoolean());
        Assert.True(holder.GetProperty("items")[0].GetProperty("canApprove").GetBoolean());
    }

    [Fact]
    public async Task Pending_PrivilegedCall_CannotBeApprovedByTheUserWhoStartedTheRun()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "wipe_disk");
        var registry = Registry("wipe_disk", ToolRisk.Privileged);

        var requester = Json(await Controller(runs, "t1", "u1", admin: true, privileged: true, tools: registry).Pending(null, null, null, 25, 0, Ct));
        var other = Json(await Controller(runs, "t1", "u2", admin: true, privileged: true, tools: registry).Pending(null, null, null, 25, 0, Ct));

        Assert.False(requester.GetProperty("items")[0].GetProperty("canApprove").GetBoolean());
        Assert.True(other.GetProperty("items")[0].GetProperty("canApprove").GetBoolean());
    }

    [Fact]
    public async Task Pending_FiltersByToolAndRisk()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "send_email");
        await WaitingRunAsync(runs, "t1", "u1", tool: "delete_rows");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("send_email", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("send_email", "d", []) { Risk = ToolRisk.Write });
        registry.Setup(r => r.GetDescriptorAsync("delete_rows", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("delete_rows", "d", []) { Risk = ToolRisk.Destructive });
        var controller = Controller(runs, "t1", "u1", tools: registry.Object);

        Assert.Equal(1, Json(await controller.Pending(null, "email", null, 25, 0, Ct)).GetProperty("total").GetInt32());
        Assert.Equal(1, Json(await controller.Pending(null, null, "destructive", 25, 0, Ct)).GetProperty("total").GetInt32());
        Assert.IsType<BadRequestObjectResult>(await controller.Pending(null, null, "nope", 25, 0, Ct));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(101, 0)]
    [InlineData(10, -1)]
    public async Task Pending_RejectsOutOfRangePaging(int limit, int offset)
        => Assert.IsType<BadRequestObjectResult>(
            await Controller(new InMemoryRunStore(), "t1", "u1").Pending(null, null, null, limit, offset, Ct));

    [Fact]
    public void SummarizeArguments_MasksSensitiveFieldsAndBoundsTheText()
    {
        var long80 = new string('x', 500);
        var summary = ApprovalsInboxController.SummarizeArguments(
            $$"""{"to":"a@b.test","apiKey":"sk-live-123","Password":"hunter2","body":"{{long80}}","nested":{"token":"zzz"},"items":[1,2]}""")!;

        Assert.Contains("to=a@b.test", summary);
        Assert.Contains("apiKey=***", summary);
        Assert.Contains("Password=***", summary);
        Assert.DoesNotContain("sk-live-123", summary);
        Assert.DoesNotContain("hunter2", summary);
        Assert.DoesNotContain("zzz", summary);
        Assert.DoesNotContain(long80, summary);
        Assert.True(summary.Length <= ApprovalsInboxController.MaxSummaryLength + 1);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("not json", "(arguments not shown)")]
    [InlineData("[\"secret\"]", "(arguments not shown)")]
    [InlineData("{}", "(no arguments)")]
    public void SummarizeArguments_HandlesMissingAndMalformedInput(string? json, string? expected)
        => Assert.Equal(expected, ApprovalsInboxController.SummarizeArguments(json));

    [Fact]
    public async Task History_ListsDecisionsFromTheAuditTrail_WithTheDeciderAndReason()
    {
        var runs = new InMemoryRunStore();
        var runId = await WaitingRunAsync(runs, "t1", "u1");
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalRejected, "t1", "admin-1", runId, "call-1", Ct, "wrong recipient");
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t2", "admin-9", Guid.NewGuid(), "x", Ct);
        var controller = Controller(runs, "t1", "admin-1", admin: true, audit: audit);

        var body = Json(await controller.History(null, null, null, null, null, null, 25, 0, Ct));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal("rejected", item.GetProperty("decision").GetString());
        Assert.Equal("admin-1", item.GetProperty("decidedBy").GetString());
        Assert.Equal("wrong recipient", item.GetProperty("reason").GetString());
        Assert.Equal(runId, item.GetProperty("runId").GetGuid());
        Assert.Equal("Support agent", item.GetProperty("agentName").GetString());
    }

    [Fact]
    public async Task History_MemberSeesOnlyTheirOwnDecisions_AndDecisionFilterApplies()
    {
        var runs = new InMemoryRunStore();
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", "u1", Guid.NewGuid(), "a", Ct);
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalRejected, "t1", "u1", Guid.NewGuid(), "b", Ct);
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", "u2", Guid.NewGuid(), "c", Ct);
        var controller = Controller(runs, "t1", "u1", audit: audit);

        Assert.Equal(2, Json(await controller.History(null, null, null, null, null, null, 25, 0, Ct)).GetProperty("total").GetInt32());
        Assert.Equal(1, Json(await controller.History("approved", null, null, null, null, null, 25, 0, Ct)).GetProperty("total").GetInt32());
        Assert.IsType<BadRequestObjectResult>(await controller.History("maybe", null, null, null, null, null, 25, 0, Ct));
        // A member cannot widen the view to another decider.
        Assert.Equal(2, Json(await controller.History(null, null, null, "u2", null, null, 25, 0, Ct)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task History_ShowsTheToolAndRiskTheDecisionRecorded_EvenWhenTheRunIsGone_AndFiltersByTool()
    {
        var runs = new InMemoryRunStore(); // the runs of the decisions were deleted
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(
            audit, SecurityAuditAction.ToolApprovalGranted, "t1", "admin-1", Guid.NewGuid(), "call-1", Ct, toolName: "send_email", risk: ToolRisk.Write);
        await ToolApprovalAudit.RecordAsync(
            audit, SecurityAuditAction.ToolApprovalRejected, "t1", "admin-1", Guid.NewGuid(), "call-2", Ct, "no", toolName: "delete_file", risk: ToolRisk.Destructive);
        await ToolApprovalAudit.RecordAsync(
            audit, SecurityAuditAction.ToolApprovalGranted, "t1", "admin-1", Guid.NewGuid(), "call-3", Ct, toolName: "mystery_tool", risk: null);
        var controller = Controller(runs, "t1", "admin-1", admin: true, audit: audit);

        var all = Json(await controller.History(null, null, null, null, null, null, 25, 0, Ct));

        Assert.Equal(3, all.GetProperty("total").GetInt32());
        var byTool = all.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("toolCallId").GetString()!);
        Assert.Equal("send_email", byTool["call-1"].GetProperty("toolName").GetString());
        Assert.Equal("Write", byTool["call-1"].GetProperty("risk").GetString());
        Assert.Equal("Destructive", byTool["call-2"].GetProperty("risk").GetString());
        Assert.Equal("no", byTool["call-2"].GetProperty("reason").GetString());
        Assert.Equal("mystery_tool", byTool["call-3"].GetProperty("toolName").GetString());
        Assert.Equal(JsonValueKind.Null, byTool["call-3"].GetProperty("risk").ValueKind);

        var filtered = Json(await controller.History(null, null, "DELETE", null, null, null, 25, 0, Ct));
        var only = Assert.Single(filtered.GetProperty("items").EnumerateArray());
        Assert.Equal("call-2", only.GetProperty("toolCallId").GetString());
    }

    [Fact]
    public async Task AuditDetail_RoundTripsTheToolAndRisk_AndAForgedToolCallIdCannotFakeThem()
    {
        var runId = Guid.NewGuid();
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(
            audit, SecurityAuditAction.ToolApprovalGranted, "t", "u", runId, "x Tool: fake Risk: Privileged. Reason: forged", Ct,
            "because", toolName: "real_tool", risk: ToolRisk.Write);
        await ToolApprovalAudit.RecordAsync(
            audit, SecurityAuditAction.ToolApprovalRejected, "t", "u", runId, "y", Ct, toolName: "with space Risk: Privileged.", risk: ToolRisk.ReadOnly);

        var entries = await audit.ListAsync("t", null, 10, Ct);
        var granted = entries.Single(e => e.Action == SecurityAuditAction.ToolApprovalGranted);
        Assert.True(ToolApprovalAudit.TryParseDetail(granted.Detail, out var parsedRun, out var reason, out var tool, out var risk));
        Assert.Equal(runId, parsedRun);
        Assert.Equal("because", reason);
        Assert.Equal("real_tool", tool);
        Assert.Equal(ToolRisk.Write, risk);

        var rejected = entries.Single(e => e.Action == SecurityAuditAction.ToolApprovalRejected);
        Assert.True(ToolApprovalAudit.TryParseDetail(rejected.Detail, out _, out _, out var otherTool, out var otherRisk));
        Assert.Equal("with_space_Risk:_Privileged.", otherTool);
        Assert.Equal(ToolRisk.ReadOnly, otherRisk);

        // An entry without a tool (written without facts) reads back as none.
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t", "u", runId, "z", Ct);
        var plain = (await audit.ListAsync("t", null, 10, Ct)).Single(e => e.Identifier == "z");
        Assert.True(ToolApprovalAudit.TryParseDetail(plain.Detail, out _, out _, out var none, out var noRisk));
        Assert.Null(none);
        Assert.Null(noRisk);
    }

    [Fact]
    public async Task AuditDetail_RoundTripsRunIdAndReason_AndKeepsTheLegacyTextWithoutOne()
    {
        var runId = Guid.NewGuid();
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalRejected, "t", "u", runId, "c", Ct, "no\nway");
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t", "u", runId, "d", Ct);

        var entries = await audit.ListAsync("t", null, 10, Ct);
        var rejected = entries.Single(e => e.Action == SecurityAuditAction.ToolApprovalRejected);
        var granted = entries.Single(e => e.Action == SecurityAuditAction.ToolApprovalGranted);
        Assert.True(ToolApprovalAudit.TryParseDetail(rejected.Detail, out var parsedRun, out var reason));
        Assert.Equal(runId, parsedRun);
        Assert.Equal("no way", reason);
        Assert.True(ToolApprovalAudit.TryParseDetail(granted.Detail, out _, out var none));
        Assert.Null(none);
        Assert.Equal($"Run {runId:N}: tool call d approved.", granted.Detail);
        Assert.False(ToolApprovalAudit.TryParseDetail("something else", out _, out _));
    }
}
