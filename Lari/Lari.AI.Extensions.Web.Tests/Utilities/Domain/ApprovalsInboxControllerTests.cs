using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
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
using Microsoft.Extensions.DependencyInjection;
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
        IToolRegistry? tools = null, InMemorySecurityAuditStore? audit = null, IAgentRunEventStore? events = null,
        IChannelApprovalPromptStore? prompts = null, IApprovalAccessCheck? access = null,
        IPermissionCatalog? catalog = null, params Claim[] more)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        if (admin) claims.AddRange(TestAccess.Administrator());
        if (privileged) claims.Add(new Claim(LariClaimTypes.Permission, LariPermissions.ToolsPrivileged));
        claims.AddRange(more);
        var agents = new Mock<IAgentRegistry>();
        agents.Setup(a => a.GetAsync(It.IsAny<AgentId>(), It.IsAny<string>(), It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentDefinition { Id = new AgentId(Guid.NewGuid()), VersionId = new AgentVersionId(Guid.NewGuid()), Name = "Support agent", Description = "d", TenantId = tenant });
        return new ApprovalsInboxController(runs, agents.Object, events, tools, null, audit, prompts: prompts,
            accessChecks: access is null ? null : [access], permissionCatalog: catalog)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                    // No services: nobody here is offered to approve alone.
                    RequestServices = new ServiceCollection().BuildServiceProvider()
                }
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

    private static IApprovalAccessCheck Reaches(string brand)
    {
        var check = new Mock<IApprovalAccessCheck>();
        check.Setup(c => c.MayApproveAsync(It.IsAny<ApprovalPreviewRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ApprovalPreviewRequest request, CancellationToken _) => ValueTask.FromResult(request.Context.Arguments.Contains(brand)));
        return check.Object;
    }

    [Fact]
    public async Task Pending_DoesNotListOrCountWhatTheAccessRulesRefuse()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", args: "{\"brandId\":\"mine\"}");
        await WaitingRunAsync(runs, "t1", "u2", args: "{\"brandId\":\"other\",\"caption\":\"Secret launch\"}");

        var body = Json(await Controller(runs, "t1", "admin", admin: true, access: Reaches("mine")).Pending(null, null, null, 25, 0, Ct));

        Assert.Equal(1, body.GetProperty("total").GetInt32());
        Assert.DoesNotContain("Secret launch", body.GetRawText());
    }

    [Fact]
    public async Task Pending_ARuleThatFails_ShowsNothing()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1");
        var check = new Mock<IApprovalAccessCheck>();
        check.Setup(c => c.MayApproveAsync(It.IsAny<ApprovalPreviewRequest>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("store down"));

        var body = Json(await Controller(runs, "t1", "admin", admin: true, access: check.Object).Pending(null, null, null, 25, 0, Ct));

        Assert.Equal(0, body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task History_DoesNotListOrCountADecisionTheReaderDoesNotReach()
    {
        var runs = new InMemoryRunStore();
        var audit = new InMemorySecurityAuditStore();
        var hidden = await WaitingRunAsync(runs, "t1", "u2", args: "{\"brandId\":\"other\"}");
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalRejected, "t1", "u2", hidden, "call-1", Ct);

        var body = Json(await Controller(runs, "t1", "admin", admin: true, audit: audit, access: Reaches("mine"))
            .History(null, null, null, null, null, null, 25, 0, Ct));

        Assert.Equal(0, body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Pending_WithoutThePermissionsOfTheTool_HidesWhatAnotherPersonAskedFor()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "publish_post", args: "{\"caption\":\"Launch\"}");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("publish_post", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("publish_post", "desc", []) { RequiresApproval = true, RequiredPermissions = ["marketing.write"] });

        var body = Json(await Controller(runs, "t1", "admin", admin: true, tools: registry.Object).Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.False(item.GetProperty("canApprove").GetBoolean());
        Assert.DoesNotContain("Launch", item.GetRawText());
    }

    [Theory]
    // The role runs the tool in the administrator's own chat, so it approves the same action of another person.
    [InlineData(true, false, false, true)]
    // A grant-restricted permission is held by nobody through the role alone.
    [InlineData(true, true, false, false)]
    // A narrowed access token never gets what the role would give the person.
    [InlineData(true, false, true, false)]
    // Seeing every run is not the role.
    [InlineData(false, false, false, false)]
    public async Task Pending_TheAdministratorRole_DecidesWhatItWouldRunInItsOwnChat(bool role, bool restricted, bool token, bool may)
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "publish_post", args: "{\"caption\":\"Launch\"}");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("publish_post", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("publish_post", "desc", []) { RequiresApproval = true, RequiredPermissions = ["marketing.write"] });
        var catalog = new Mock<IPermissionCatalog>();
        catalog.Setup(c => c.GetAsync("t1", It.IsAny<CancellationToken>())).ReturnsAsync(new PermissionCatalogSnapshot(
            [new PermissionCatalogArea("marketing", "Marketing", 1,
                [new PermissionCatalogEntry("marketing.write", "marketing", "Write", "d", "module", false, []) { RestrictedGrant = restricted }])], []));
        var claims = new List<Claim> { new(LariClaimTypes.Permission, LariPermissions.RunsManageAll) };
        if (role) claims.Add(new Claim(ClaimTypes.Role, LariRoles.Administrator));
        if (token) claims.Add(new Claim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken));

        var body = Json(await Controller(runs, "t1", "admin", tools: registry.Object, catalog: catalog.Object, more: [.. claims])
            .Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(may, item.GetProperty("canApprove").GetBoolean());
        Assert.Equal(may, item.GetRawText().Contains("Launch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pending_ShowsTheRedactedFullArguments_NextToTheSummary()
    {
        var runs = new InMemoryRunStore();
        var args = JsonSerializer.Serialize(new
        {
            name = "Launch",
            sections = new[] { new { title = "Hook", body = new string('b', 300) } },
            apiKey = "sk-supersecretvalue1234",
            note = "Authorization: Bearer abcdefghijklmnop1234"
        });
        await WaitingRunAsync(runs, "t1", "u1", tool: "save_template", args: args);

        var raw = Json(await Controller(runs, "t1", "u1", tools: Registry("save_template", ToolRisk.Write)).Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(raw.GetProperty("items").EnumerateArray());
        var arguments = item.GetProperty("arguments");
        Assert.Equal("Launch", arguments.GetProperty("name").GetString());
        Assert.Equal(300, arguments.GetProperty("sections")[0].GetProperty("body").GetString()!.Length);
        Assert.Equal(SensitiveText.Mask, arguments.GetProperty("apiKey").GetString());
        Assert.DoesNotContain("supersecretvalue", item.GetRawText());
        Assert.DoesNotContain("abcdefghijklmnop1234", item.GetRawText());
        Assert.False(item.GetProperty("argumentsTruncated").GetBoolean());
        Assert.Contains("name=Launch", item.GetProperty("argumentsSummary").GetString());
    }

    [Fact]
    public async Task Pending_CutsAValueOverTheCap_AndSaysWhichField()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "save_template", args: JsonSerializer.Serialize(new { body = new string('x', ApprovalArguments.MaxValueLength + 1) }));

        var raw = Json(await Controller(runs, "t1", "u1", tools: Registry("save_template", ToolRisk.Write)).Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(raw.GetProperty("items").EnumerateArray());
        Assert.True(item.GetProperty("argumentsTruncated").GetBoolean());
        Assert.Equal("body", Assert.Single(item.GetProperty("argumentsTruncatedFields").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Pending_OfAToolThatHidesItsArguments_ShowsOnlyTheSummary()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "store_credential", args: """{"label":"prod","value":"plain-text-secret"}""");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("store_credential", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("store_credential", "d", []) { Risk = ToolRisk.Write, RequiresApproval = true, HideApprovalArguments = true });

        var raw = Json(await Controller(runs, "t1", "u1", tools: registry.Object).Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(raw.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("arguments").ValueKind);
        Assert.Contains("label=prod", item.GetProperty("argumentsSummary").GetString());
    }

    [Fact]
    public async Task Pending_OfAToolTheRegistryNoLongerResolves_ShowsNoArguments()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t1", "u1", tool: "gone_tool", args: """{"a":"b"}""");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((ToolDescriptor?)null);

        var raw = Json(await Controller(runs, "t1", "u1", tools: registry.Object).Pending(null, null, null, 25, 0, Ct));

        var item = Assert.Single(raw.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("arguments").ValueKind);
    }

    [Fact]
    public async Task Pending_NeverGivesTheArgumentsOfAnotherTenantOrAnotherUser()
    {
        var runs = new InMemoryRunStore();
        await WaitingRunAsync(runs, "t2", "u1", args: """{"body":"tenant-two-content"}""");
        await WaitingRunAsync(runs, "t1", "u2", args: """{"body":"other-user-content"}""");

        var member = Json(await Controller(runs, "t1", "u1").Pending(null, null, null, 25, 0, Ct));
        var admin = Json(await Controller(runs, "t1", "admin", admin: true).Pending(null, null, null, 25, 0, Ct));

        Assert.Equal(0, member.GetProperty("total").GetInt32());
        Assert.DoesNotContain("tenant-two-content", member.GetRawText());
        Assert.DoesNotContain("other-user-content", member.GetRawText());
        Assert.Contains("other-user-content", admin.GetRawText());
        Assert.DoesNotContain("tenant-two-content", admin.GetRawText());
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
        Assert.True(requester.GetProperty("items")[0].GetProperty("requiresAnotherPerson").GetBoolean());
        Assert.False(other.GetProperty("items")[0].GetProperty("requiresAnotherPerson").GetBoolean());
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

    [Theory]
    [InlineData("u1", false, true)]
    [InlineData("other", false, false)]
    [InlineData("other", true, true)]
    public async Task History_ShowsTheArgumentSummaryOfAnotherPerson_OnlyWithWhatTheToolAsks(string reader, bool holds, bool shown)
    {
        var runs = new InMemoryRunStore();
        var runId = await WaitingRunAsync(runs, "t1", "u1", "crm_create_company");
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", reader, runId, "call-1", Ct,
            toolName: "crm_create_company");
        var events = new Mock<IAgentRunEventStore>();
        events.Setup(e => e.GetByRunAsync("t1", new AgentRunId(runId), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentRunEvent(AgentRunEventType.ApprovalRequested, "asked", DateTimeOffset.UtcNow)
                { RunId = new AgentRunId(runId), TenantId = "t1", Data = new { toolCallId = "call-1", arguments = "{\"name\":\"Acme Secret\"}" } }]);
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("crm_create_company", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("crm_create_company", "d", []) { RequiredPermissions = [LariPermissions.ToolsPrivileged] });

        var body = Json(await Controller(runs, "t1", reader, privileged: holds, tools: registry.Object, audit: audit, events: events.Object)
            .History(null, null, null, null, null, null, 25, 0, Ct));

        Assert.Equal(shown, body.GetRawText().Contains("Acme Secret"));
    }

    [Theory]
    [InlineData("admin", false, 0)]
    [InlineData("admin", true, 1)]
    [InlineData("u1", false, 1)]
    public async Task History_ListsAnotherPersonsDecision_OnlyWithWhatTheToolAsks(string reader, bool holds, int listed)
    {
        var runs = new InMemoryRunStore();
        var runId = await WaitingRunAsync(runs, "t1", "u1", "crm_update_company");
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalRejected, "t1", "u2", runId, "call-1", Ct,
            "change the sector to industry", toolName: "crm_update_company");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("crm_update_company", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("crm_update_company", "d", []) { RequiredPermissions = [holds ? LariPermissions.ToolsPrivileged : "enterprise.crm.write"] });

        var body = Json(await Controller(runs, "t1", reader, admin: true, privileged: holds, tools: registry.Object, audit: audit)
            .History(null, null, null, null, null, null, 25, 0, Ct));

        Assert.Equal(listed, body.GetProperty("total").GetInt32());
        Assert.Equal(listed == 1, body.GetRawText().Contains("industry"));
    }

    [Fact]
    public async Task History_ListsAnotherPersonsDecision_ToNobodyWithoutThePermission_WhenTheRunIsGone()
    {
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", "u2", Guid.NewGuid(), "call-1", Ct,
            toolName: "crm_update_company");
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync("crm_update_company", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolDescriptor?)new ToolDescriptor("crm_update_company", "d", []) { RequiredPermissions = ["enterprise.crm.write"] });

        var body = Json(await Controller(new InMemoryRunStore(), "t1", "admin", admin: true, tools: registry.Object, audit: audit)
            .History(null, null, null, null, null, null, 25, 0, Ct));

        Assert.Equal(0, body.GetProperty("total").GetInt32());
    }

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
    public async Task History_SaysThroughWhichChannelARequestWasSent_EvenWhenAScreenDecidedIt()
    {
        var runs = new InMemoryRunStore();
        var runId = await WaitingRunAsync(runs, "t1", "u1");
        var audit = new InMemorySecurityAuditStore();
        await ToolApprovalAudit.RecordAsync(audit, SecurityAuditAction.ToolApprovalGranted, "t1", "u1", runId, "call-1", Ct);
        var prompts = new InMemoryChannelApprovalPromptStore();
        var prompt = new ChannelApprovalPrompt
        {
            Id = Guid.NewGuid(), TenantId = "t1", Channel = "whatsapp", ChannelAccountId = "a", ExternalConversationId = "c",
            SenderId = "s", ApproverUserId = "u1", RootRunId = runId, TargetRunId = runId, ToolCallId = "call-1", ToolName = "tool",
            ArgumentsHash = "h", PromptHash = "h", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        await prompts.TryOpenAsync(prompt, Ct);
        await prompts.SetOutboundMessageIdAsync("t1", prompt.Id, "m1", Ct);

        var body = Json(await Controller(runs, "t1", "u1", audit: audit, prompts: prompts)
            .History(null, null, null, null, null, null, 25, 0, Ct));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal("whatsapp", item.GetProperty("sentVia").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("decidedVia").ValueKind);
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
