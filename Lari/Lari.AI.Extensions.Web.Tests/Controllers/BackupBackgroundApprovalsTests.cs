using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>Background actions on the backup approver's screen and on the requester's own.</summary>
public sealed class BackupBackgroundApprovalsTests
{
    private const string Tenant = "acme";
    private static readonly string Secret = Totp.GenerateSecret();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Host
    {
        public Clock Clock { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public BackgroundActionService Actions { get; }
        public Mock<IToolRegistry> Registry { get; } = new();
        public List<IApprovalPreviewSource> PreviewSources { get; } = [];
        public List<IApprovalAccessCheck> AccessChecks { get; } = [];
        public ServiceProvider Services { get; private set; } = null!;

        public Host()
        {
            Actions = new BackgroundActionService(
                new InMemoryBackgroundActionStore(), new BackgroundActionNotifier(new InMemoryRunEventBus(), audit: Audit),
                new BackgroundActionOptions(), clock: Clock);
            Registry.Setup(r => r.GetDescriptorAsync("wipe", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Descriptor);
        }

        private static ToolDescriptor Descriptor => new("wipe", "d", []) { Risk = ToolRisk.Privileged, RequiresApproval = true };

        public static async Task<Host> CreateAsync(string? backup = "partner", bool thirdApprover = false)
        {
            var host = new Host();
            var users = new InMemoryUserAccessStore();
            var now = DateTimeOffset.UtcNow;
            string[] approvers = thirdApprover ? ["owner", "second"] : ["owner"];
            foreach (var id in new[] { "owner", "partner", "second" })
            {
                await users.UpsertAsync(new UserAccessAccount(
                    new UserAccessProfile(id, Tenant, $"{id}@example.test", id, [], [], true, now, now), "hash", "salt", 1)
                {
                    MfaSecret = new EncryptedValue(Secret, "iv")
                });
            }

            var access = new Mock<IEffectiveAccessResolver>();
            access.Setup(r => r.ResolveAsync(Tenant, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string tenant, string user, CancellationToken _) => ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(
                    user, tenant, "", "", "", [], [], [], approvers.Contains(user) ? [LariPermissions.ToolsPrivileged] : [])));
            var encryption = new Mock<ISecretEncryptionService>();
            encryption.Setup(s => s.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Returns((string cipher, string _) => cipher);
            var services = new ServiceCollection();
            services.AddSingleton<IUserAccessStore>(users);
            services.AddSingleton(access.Object);
            services.AddSingleton(encryption.Object);
            services.AddSingleton<ILoginAttemptStore>(new InMemoryLoginAttemptStore());
            services.AddSingleton<ISecurityAuditStore>(host.Audit);
            services.AddSingleton(new ToolApprovalOptions
            {
                BackupApprovers = backup is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [Tenant] = backup }
            });
            host.Services = services.BuildServiceProvider();
            return host;
        }

        public async Task<BackgroundAction> RequestAsync(string user = "owner")
            => (await Actions.RequestAsync(new BackgroundActionRequest(
                Tenant, user, Guid.NewGuid(), "agent", Guid.NewGuid(), null, null, "call-1", "wipe", """{"to":"x"}""", Descriptor, null), Ct)).Action;

        private ControllerContext Context(string user, bool personalToken)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, Tenant),
                new(LariClaimTypes.Permission, LariPermissions.ToolsPrivileged)
            };
            if (personalToken) claims.Add(new(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken));
            return new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), RequestServices = Services }
            };
        }

        public BackupApprovalsController Backup(string user = "partner", bool personalToken = false)
        {
            var runs = new Mock<IRunStore>();
            runs.Setup(r => r.ListByStateAsync(
                    It.IsAny<string>(), It.IsAny<AgentRunState>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            runs.Setup(r => r.GetAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((AgentRunId id, string tenant, CancellationToken _)
                    => new AgentRun(id, new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Completed, "x", tenant,
                        DateTimeOffset.UtcNow) { UserId = "owner" });
            return new BackupApprovalsController(
                Mock.Of<IAgentRuntime>(), Mock.Of<IAgentRunOrchestrator>(), runs.Object, new InMemoryRunEventBus(),
                NullLogger<BackupApprovalsController>.Instance, Audit, Registry.Object,
                previewSources: PreviewSources, actions: Actions, accessChecks: AccessChecks)
            { ControllerContext = Context(user, personalToken) };
        }

        public BackgroundApprovalsController Own(string user = "owner")
        {
            // Every run of these actions reads as a finished run of the owner.
            var runs = new Mock<IRunStore>();
            runs.Setup(r => r.GetAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((AgentRunId id, string tenant, CancellationToken _)
                    => new AgentRun(id, new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Completed, "x", tenant,
                        DateTimeOffset.UtcNow) { UserId = "owner" });
            return new BackgroundApprovalsController(Actions, Registry.Object, runs: runs.Object, accessChecks: AccessChecks)
            {
                ControllerContext = Context(user, personalToken: false)
            };
        }
    }

    private static string Code() => Totp.ComputeCode(Secret, DateTimeOffset.UtcNow);

    private static async Task<int> CountAsync(BackupApprovalsController controller)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Pending(Ct)).Value)
            .GetProperty("items").GetArrayLength();

    [Fact]
    public async Task TheBackupSeesAndApproves_AndTheAuditSaysWhoAndWhy()
    {
        var host = await Host.CreateAsync();
        var action = await host.RequestAsync();

        Assert.Equal(1, await CountAsync(host.Backup()));
        var result = await host.Backup().ApproveBackground(action.Id, new BackupApprovalRequest(Code(), "She is outside"), Ct);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("partner", (await host.Actions.GetAsync(Tenant, action.Id, Ct))!.DecidedBy);
        var audited = await host.Audit.ListAsync(Tenant, null, 100, Ct);
        Assert.Contains(audited, entry => entry.Action == SecurityAuditAction.ToolApprovalGranted
            && entry.UserId == "partner" && entry.Detail.Contains("backup approver") && entry.Detail.Contains("She is outside"));
    }

    [Fact]
    public async Task ApprovingWhatNoLongerExists_IsRefused()
    {
        var host = await Host.CreateAsync();
        var gone = new Mock<IApprovalPreviewSource>();
        gone.Setup(source => source.Handles("wipe")).Returns(true);
        gone.Setup(source => source.ReadAsync(It.IsAny<ApprovalPreviewRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApprovalPreview { Missing = true });
        host.PreviewSources.Add(gone.Object);
        var action = await host.RequestAsync();

        var result = await host.Backup().ApproveBackground(action.Id, new BackupApprovalRequest(Code(), "go on"), Ct);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await host.Actions.GetAsync(Tenant, action.Id, Ct))!.Status);
    }

    [Fact]
    public async Task AnApproverWithoutAccessToTheAction_IsRefused_AsBackupAndOnTheirOwn()
    {
        var host = await Host.CreateAsync();
        var check = new Mock<IApprovalAccessCheck>();
        host.AccessChecks.Add(check.Object);
        var action = await host.RequestAsync();

        var backup = await host.Backup().ApproveBackground(action.Id, new BackupApprovalRequest(Code(), "go on"), Ct);
        var own = await host.Own().Approve(action.Id, Ct, new(Code(), "I am at the door"));

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(backup).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(own).StatusCode);
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await host.Actions.GetAsync(Tenant, action.Id, Ct))!.Status);
    }

    [Fact]
    public async Task AnActionTheReaderDoesNotReach_IsNotListedNorRead()
    {
        var host = await Host.CreateAsync();
        host.AccessChecks.Add(new Mock<IApprovalAccessCheck>().Object);
        var action = await host.RequestAsync();

        var own = Assert.IsType<OkObjectResult>(await host.Own().List("pending", null, null, null, 25, 0, Ct));

        Assert.Equal(0, await CountAsync(host.Backup()));
        Assert.Equal(0, JsonSerializer.SerializeToElement(own.Value).GetProperty("items").GetArrayLength());
        Assert.IsType<NotFoundResult>(await host.Own().Get(action.Id, Ct));
    }

    [Fact]
    public async Task TheService_RefusesAnApprovalWhoseRunCannotBeRead()
    {
        var check = new Mock<IApprovalAccessCheck>();
        check.Setup(c => c.MayApproveAsync(It.IsAny<ApprovalPreviewRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var actions = new BackgroundActionService(
            new InMemoryBackgroundActionStore(), new BackgroundActionNotifier(new InMemoryRunEventBus()),
            new BackgroundActionOptions(), accessChecks: [check.Object]);
        var action = (await actions.RequestAsync(new BackgroundActionRequest(
            Tenant, "owner", Guid.NewGuid(), "agent", Guid.NewGuid(), null, null, "call-1", "send", "{}",
            new ToolDescriptor("send", "d", []) { RequiresApproval = true }, null), Ct)).Action;

        var result = await actions.ApproveAsync(Tenant, action.Id, "partner", Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, result.Outcome);
        Assert.Equal(ApprovalAccess.Refused, result.Message);
    }

    [Fact]
    public async Task DenyingTakesAReason_AndNoCode()
    {
        var host = await Host.CreateAsync();
        var action = await host.RequestAsync();

        Assert.IsType<BadRequestObjectResult>(await host.Backup().RejectBackground(action.Id, new BackupRejectionRequest(" "), Ct));
        Assert.IsType<OkObjectResult>(await host.Backup().RejectBackground(action.Id, new BackupRejectionRequest("Not tonight"), Ct));
        Assert.Equal(BackgroundActionStatus.Rejected, (await host.Actions.GetAsync(Tenant, action.Id, Ct))!.Status);
    }

    [Theory]
    [InlineData("partner", true, "partner", false)] // a personal token
    [InlineData("partner", false, null, false)] // no backup configured
    [InlineData("owner", false, "partner", false)] // the requester
    [InlineData("partner", false, "partner", true)] // a third approver can decide
    public async Task AnyoneElse_GetsNothing(string caller, bool personalToken, string? backup, bool thirdApprover)
    {
        var host = await Host.CreateAsync(backup, thirdApprover);
        var action = await host.RequestAsync();
        var controller = host.Backup(caller, personalToken);

        Assert.Equal(0, await CountAsync(controller));
        Assert.IsType<NotFoundResult>(await controller.ApproveBackground(action.Id, new BackupApprovalRequest(Code(), "why not"), Ct));
        Assert.IsType<NotFoundResult>(await controller.RejectBackground(action.Id, new BackupRejectionRequest("why not"), Ct));
    }

    [Fact]
    public async Task AnExpiredAction_IsNotListedNorDecided()
    {
        var host = await Host.CreateAsync();
        var action = await host.RequestAsync();
        host.Clock.Now = action.ExpiresAt.AddMinutes(1);

        Assert.Equal(0, await CountAsync(host.Backup()));
        Assert.IsType<NotFoundResult>(await host.Backup().ApproveBackground(action.Id, new BackupApprovalRequest(Code(), "too late"), Ct));
    }

    [Theory]
    [InlineData("partner")]
    [InlineData(null)]
    public async Task TheRequesterApprovesTheirOwn_OnlyWhileNoBackupCan(string? backup)
    {
        var host = await Host.CreateAsync(backup);
        var action = await host.RequestAsync();

        var result = await host.Own().Approve(action.Id, Ct, new(Code(), "I am at the door"));

        Assert.Equal(backup is null, result is OkObjectResult);
        Assert.Equal(backup is not null, result is ConflictObjectResult);
    }
}
