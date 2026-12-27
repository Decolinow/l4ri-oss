using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Plans.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>Who sees and changes a work plan, when a change needs a new approval, and the bounds of the tenant settings.</summary>
public sealed class PlansControllerTests
{
    private const string Tenant = "t1";
    private const string Owner = "owner";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ControllerContext As(string userId, string tenantId, params string[] permissions)
    {
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, userId),
            new(LariClaimTypes.TenantId, tenantId),
            .. permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission))
        ];
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } };
    }

    private static PlansController Controller(IWorkPlanStore? store, string userId, params string[] permissions)
        => new(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store) { ControllerContext = As(userId, Tenant, permissions) };

    private static async Task<(InMemoryWorkPlanStore Store, WorkPlan Plan)> RunningPlanAsync()
    {
        var store = new InMemoryWorkPlanStore();
        var plan = new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Report", "Write the report", Guid.NewGuid(), Now)
        {
            Tasks = [new PlanTask("t1", "Draft", "Write it", PlanAssignee.Human("editor")) { DoneWhen = [DoneCheck.Human("Read it")] }]
        }.Submit(requiresApproval: false, Now);
        return (store, await store.CreateAsync(plan, Ct));
    }

    private static int? Status(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode,
        StatusCodeResult s => s.StatusCode,
        _ => null
    };

    [Fact]
    public async Task AnotherUsersPlanIsHiddenWithoutThePermissionAndReadOnlyWithReadAll()
    {
        var (store, plan) = await RunningPlanAsync();

        Assert.IsType<NotFoundResult>(await Controller(store, "other", LariPermissions.PlansRead).Get(plan.Id, Ct));

        var reader = Controller(store, "other", LariPermissions.PlansRead, LariPermissions.PlansManage, LariPermissions.RunsReadAll);
        Assert.Equal(200, Status(await reader.Get(plan.Id, Ct)));
        Assert.Equal(403, Status(await reader.Pause(plan.Id, new PausePlanRequest(), Ct)));
        Assert.Equal(WorkPlanStatus.Running, (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    // A reader restricted to brand "a": another person's work is theirs to read only when pinned to it.
    private sealed class OnlyBrandA : IApprovalAccessCheck
    {
        public ValueTask<bool> MayApproveAsync(ApprovalPreviewRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(request.Context.ToolName == ApprovalAccess.WorkReading && request.Context.BrandId == "a");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("b")]
    public async Task AnotherUsersPlanOutsideTheReadersScopeIsNeitherShownNorCounted(string? brand)
    {
        var store = new InMemoryWorkPlanStore();
        var plan = await store.CreateAsync(
            new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Report", "Write the report", Guid.NewGuid(), Now) { BrandId = brand }, Ct);
        await store.CreateAsync(
            new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Own brand", "Write it", Guid.NewGuid(), Now) { BrandId = "a" }, Ct);
        var reader = new PlansController(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store, accessChecks: [new OnlyBrandA()])
        {
            ControllerContext = As("other", Tenant, LariPermissions.PlansRead, LariPermissions.PlansManage, LariPermissions.RunsReadAll, LariPermissions.RunsManageAll)
        };

        var list = Assert.IsType<PlanListResponse>(Assert.IsType<OkObjectResult>(await reader.List(null, "all", cancellationToken: Ct)).Value);
        Assert.Equal(1, list.Total);
        Assert.IsType<NotFoundResult>(await reader.Get(plan.Id, Ct));
        Assert.IsType<NotFoundResult>(await reader.Events(plan.Id, cancellationToken: Ct));
        Assert.IsType<NotFoundResult>(await reader.Cancel(plan.Id, null, Ct));
    }

    [Fact]
    public async Task ListingOtherUsersNeedsReadAll()
    {
        var (store, _) = await RunningPlanAsync();

        Assert.Equal(403, Status(await Controller(store, "other", LariPermissions.PlansRead).List(null, "all", cancellationToken: Ct)));
        var own = Assert.IsType<OkObjectResult>(await Controller(store, "other", LariPermissions.PlansRead).List(null, null, cancellationToken: Ct));
        Assert.Empty(Assert.IsType<PlanListResponse>(own.Value).Items);
    }

    [Fact]
    public async Task AddedWorkWaitsForANewApprovalWhenTheEditorMayNotApprove()
    {
        var (store, plan) = await RunningPlanAsync();
        var add = new PlanOperationRequest("add_task")
        {
            Task = new PlanTaskRequest("t2", "Check", "Check it", PlanAssignee.Human("editor")) { DoneWhen = [DoneCheck.Human("Read it")] }
        };

        var result = await Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage)
            .Edit(plan.Id, new EditPlanRequest(plan.Version, [add]), Ct);

        Assert.Equal(200, Status(result));
        Assert.Equal(WorkPlanStatus.AwaitingApproval, (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    [Theory]
    [InlineData(Owner, 200, LariPermissions.PlansApprove)]
    [InlineData("boss", 200, LariPermissions.PlansApprove, LariPermissions.RunsManageAll)]
    [InlineData("other", 404, LariPermissions.PlansApprove)]
    [InlineData("reader", 403, LariPermissions.PlansApprove, LariPermissions.RunsReadAll)]
    public async Task APlanIsApprovedByItsOwnerAndAnotherUsersOnlyWithManageAll(string user, int expected, params string[] permissions)
    {
        var store = new InMemoryWorkPlanStore();
        var plan = await store.CreateAsync(new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Report", "Write the report", Guid.NewGuid(), Now)
        {
            Tasks = [new PlanTask("t1", "Draft", "Write it", PlanAssignee.Human("editor")) { DoneWhen = [DoneCheck.Human("Read it")] }]
        }.Submit(requiresApproval: true, Now), Ct);

        var result = await Controller(store, user, [LariPermissions.PlansRead, .. permissions])
            .Approve(plan.Id, new ApprovePlanRequest(plan.Version), Ct);

        Assert.Equal(expected, result is NotFoundResult ? 404 : Status(result));
        Assert.Equal(
            expected == 200 ? WorkPlanStatus.Running : WorkPlanStatus.AwaitingApproval,
            (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    [Fact]
    public async Task AnEditChoosesOnlyTheOrganizationsAdvisorAndThenWaitsForApproval()
    {
        var (store, plan) = await RunningPlanAsync();
        var settings = new InMemoryPlanSettingsStore();
        await settings.TrySaveAsync(
            new PlanSettings(Tenant, new PlanLimits { AdvisorModel = "claude-opus-5-5" }, PlanApprovalMode.Always, 0), Ct);
        var owner = new PlansController(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store, settings)
        {
            ControllerContext = As(Owner, Tenant, LariPermissions.PlansRead, LariPermissions.PlansManage)
        };
        static PlanOperationRequest Advisor(string model) => new("set_limits") { Limits = new PlanLimitsRequest { AdvisorModel = model } };

        Assert.Equal(422, Status(await owner.Edit(plan.Id, new EditPlanRequest(plan.Version, [Advisor("claude-fable-5-2")]), Ct)));
        Assert.Equal(200, Status(await owner.Edit(plan.Id, new EditPlanRequest(plan.Version, [Advisor("claude-opus-5-5")]), Ct)));
        Assert.Equal(WorkPlanStatus.AwaitingApproval, (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    [Fact]
    public async Task ALimitAboveTheCeilingAndAStaleVersionAreRefused()
    {
        var (store, plan) = await RunningPlanAsync();
        var owner = Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage);
        var raise = new PlanOperationRequest("set_limits") { Limits = new PlanLimitsRequest { MaxPlanCostUsd = 500 } };

        Assert.Equal(422, Status(await owner.Edit(plan.Id, new EditPlanRequest(plan.Version, [raise]), Ct)));
        Assert.Equal(409, Status(await owner.Pause(plan.Id, new PausePlanRequest(ExpectedVersion: plan.Version + 1), Ct)));
    }

    [Fact]
    public async Task WithoutAPlanStoreTheRoutesAnswer501()
        => Assert.Equal(501, Status(await Controller(null, Owner, LariPermissions.PlansRead).Get("plan_1", Ct)));

    private sealed class Limited(string userId) : ICompanyViewRestriction
    {
        public ValueTask<bool> IsRestrictedAsync(string tenantId, string user, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(user == userId);
    }

    [Theory]
    [InlineData("all")]
    [InlineData(Owner)]
    [InlineData(null)]
    public async Task ALimitedReader_NeitherListsNorOpensNorChangesAnotherPersonsPlan(string? asked)
    {
        var (store, plan) = await RunningPlanAsync();
        var limited = new PlansController(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store, restrictions: [new Limited("other")])
        {
            ControllerContext = As("other", Tenant, LariPermissions.PlansRead, LariPermissions.PlansManage, LariPermissions.RunsReadAll, LariPermissions.RunsManageAll)
        };

        var listed = Assert.IsType<OkObjectResult>(await limited.List(null, asked, cancellationToken: Ct));

        Assert.Empty(Assert.IsType<PlanListResponse>(listed.Value).Items);
        Assert.Equal(0, Assert.IsType<PlanListResponse>(listed.Value).Total);
        Assert.IsType<NotFoundResult>(await limited.Get(plan.Id, Ct));
        Assert.IsType<NotFoundResult>(await limited.Events(plan.Id, 0, Ct));
        Assert.IsType<NotFoundResult>(await limited.Pause(plan.Id, new PausePlanRequest(), Ct));
        Assert.Equal(WorkPlanStatus.Running, (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    [Fact]
    public async Task ALimitedOwner_StillReadsAndListsTheirOwnPlan()
    {
        var (store, plan) = await RunningPlanAsync();
        var owner = new PlansController(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store, restrictions: [new Limited(Owner)])
        {
            ControllerContext = As(Owner, Tenant, LariPermissions.PlansRead)
        };

        var listed = Assert.IsType<OkObjectResult>(await owner.List(null, null, cancellationToken: Ct));

        Assert.Single(Assert.IsType<PlanListResponse>(listed.Value).Items);
        Assert.Equal(200, Status(await owner.Get(plan.Id, Ct)));
    }

    [Fact]
    public async Task SettingsKeepTheirRangeVersionAndTheAdministratorRule()
    {
        var controller = new PlanSettingsController(NullLogger<PlanSettingsController>.Instance, new InMemoryPlanSettingsStore())
        {
            ControllerContext = As(Owner, Tenant, LariPermissions.PlansSettings)
        };

        var outOfRange = new SavePlanSettingsRequest(new PlanLimits { MaxParallelTasks = 50 }, PlanApprovalMode.Always, 0);
        Assert.Equal(422, Status(await controller.Put(outOfRange, Ct)));
        var off = new SavePlanSettingsRequest(new PlanLimits(), PlanApprovalMode.Never, 0);
        Assert.Equal(403, Status(await controller.Put(off, Ct)));
        var valid = new SavePlanSettingsRequest(new PlanLimits(), PlanApprovalMode.WhenRisky, 0);
        Assert.Equal(200, Status(await controller.Put(valid, Ct)));
        Assert.Equal(409, Status(await controller.Put(valid, Ct)));
    }

    [Fact]
    public async Task SettingsRefuseAModelThatCannotAdvise()
    {
        var controller = new PlanSettingsController(NullLogger<PlanSettingsController>.Instance, new InMemoryPlanSettingsStore(),
            advisorRules: [new OnlyOpusAdvises()])
        {
            ControllerContext = As(Owner, Tenant, LariPermissions.PlansSettings)
        };

        Assert.Equal(422, Status(await controller.Put(
            new SavePlanSettingsRequest(new PlanLimits { AdvisorModel = "gpt-5" }, PlanApprovalMode.Always, 0), Ct)));
        Assert.Equal(200, Status(await controller.Put(
            new SavePlanSettingsRequest(new PlanLimits { AdvisorModel = "claude-opus-5-5" }, PlanApprovalMode.Always, 0), Ct)));
    }

    private static readonly string[] Everything =
    [
        LariPermissions.PlansRead, LariPermissions.PlansManage, LariPermissions.PlansApprove,
        LariPermissions.RunsReadAll, LariPermissions.RunsManageAll
    ];

    private static PlanTask Work(string id, PlanTaskStatus status, params string[] dependsOn)
        => new(id, id, "Write it", PlanAssignee.Human("editor"))
        {
            Status = status,
            DependsOn = dependsOn,
            DoneWhen = [DoneCheck.Human("Read it")]
        };

    private static TaskAttempt Attempt(Guid runId, bool open) => new(1, Now) { RunIds = [runId], FinishedAt = open ? null : Now };

    private static async Task<(InMemoryWorkPlanStore Store, WorkPlan Plan)> PlanWithAsync(params PlanTask[] tasks)
    {
        var store = new InMemoryWorkPlanStore();
        var submitted = new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Report", "Write the report", Guid.NewGuid(), Now)
        {
            ApprovalMode = PlanApprovalMode.Always,
            Tasks = tasks
        }.Submit(requiresApproval: false, Now);
        return (store, await store.CreateAsync(submitted with { Tasks = tasks }, Ct));
    }

    private static PlansController Forking(
        IWorkPlanStore store, IRunStore runs, IAgentRunEventStore events, string userId, params string[] permissions)
        => new(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store, runStore: runs, eventStore: events)
        {
            ControllerContext = As(userId, Tenant, permissions)
        };

    [Theory]
    [InlineData(404, LariPermissions.PlansRead, LariPermissions.PlansManage)]
    [InlineData(403, LariPermissions.PlansRead, LariPermissions.PlansManage, LariPermissions.RunsReadAll)]
    public async Task AnotherUserCannotForkATaskAndTheRunIsNeverRead(int expected, params string[] permissions)
    {
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Failed) with { Attempts = [Attempt(Guid.NewGuid(), open: false)] });
        var runs = new Mock<IRunStore>(MockBehavior.Strict);
        var events = new Mock<IAgentRunEventStore>(MockBehavior.Strict);

        var result = await Forking(store, runs.Object, events.Object, "other", permissions)
            .Retry(plan.Id, "t1", new RetryPlanTaskRequest(FromSequence: 1), Ct);

        Assert.Equal(expected, result is NotFoundResult ? 404 : Status(result));
        Assert.Equal(plan.Version, (await store.GetAsync(Tenant, plan.Id, Ct))!.Version);
    }

    [Fact]
    public async Task SomeoneWhoManagesEveryRunForksAnotherUsersTask()
    {
        var runId = Guid.NewGuid();
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Failed) with { Attempts = [Attempt(runId, open: false)] });
        var run = new AgentRun(new AgentRunId(runId), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "hi", Tenant, Now)
        {
            UserId = Owner,
            ToolCallCheckpoint = new ToolCallCheckpoint([], [], TranscriptJson: "[]")
        };
        var runs = new Mock<IRunStore>();
        runs.Setup(r => r.GetAsync(new AgentRunId(runId), Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        var events = new Mock<IAgentRunEventStore>();
        events.Setup(e => e.GetByRunAsync(Tenant, new AgentRunId(runId), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentRunEvent(AgentRunEventType.RunStarted, "started", Now) { RunId = new AgentRunId(runId), TenantId = Tenant, Sequence = 1 }]);

        var result = await Forking(store, runs.Object, events.Object, "boss", Everything)
            .Retry(plan.Id, "t1", new RetryPlanTaskRequest(FromSequence: 1), Ct);

        Assert.Equal(200, Status(result));
        var stored = (await store.GetAsync(Tenant, plan.Id, Ct))!;
        Assert.Equal(new PlanForkPoint(runId, 1), stored.FindTask("t1")!.ForkFrom);
        Assert.Equal(Owner, stored.OwnerUserId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlanIsCancelledWithoutAReason(bool withBody)
    {
        var (store, plan) = await RunningPlanAsync();
        var request = withBody ? new PlanCancelRequest("  ") : null;

        var result = await Controller(store, Owner, LariPermissions.PlansManage).Cancel(plan.Id, request, Ct);

        Assert.Equal(200, Status(result));
        Assert.Equal(WorkPlanStatus.Cancelled, (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    [Theory]
    [InlineData(PlanPausedReason.NeedsInput, WorkPlanStatus.Running)]
    [InlineData(PlanPausedReason.User, WorkPlanStatus.Paused)]
    public async Task SkippingTheOnlyFailedTaskGoesOnUnlessAPersonPausedThePlan(PlanPausedReason reason, WorkPlanStatus expected)
    {
        var (store, plan) = await PlanWithAsync(
            Work("t1", PlanTaskStatus.Failed) with { Attempts = [Attempt(Guid.NewGuid(), open: false)] },
            Work("t2", PlanTaskStatus.Pending, "t1"));
        plan = (await store.TryUpdateAsync(plan.Pause(reason, false, Now), plan.Version, Ct))!;

        var result = await Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage)
            .Skip(plan.Id, "t1", new PlanReasonRequest("Not needed"), Ct);

        Assert.Equal(200, Status(result));
        Assert.Equal(expected, (await store.GetAsync(Tenant, plan.Id, Ct))!.Status);
    }

    [Fact]
    public async Task AnotherTenantSeesAndChangesNothing()
    {
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Ready));
        var outsider = new PlansController(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store)
        {
            ControllerContext = As(Owner, "t2", Everything)
        };
        var skip = new PlanOperationRequest("skip_task", "t1") { Reason = "x" };

        IActionResult[] results =
        [
            await outsider.Get(plan.Id, Ct),
            await outsider.Events(plan.Id, cancellationToken: Ct),
            await outsider.Approve(plan.Id, new ApprovePlanRequest(plan.Version), Ct),
            await outsider.Reject(plan.Id, new RejectPlanRequest(plan.Version, "x"), Ct),
            await outsider.Pause(plan.Id, new PausePlanRequest(), Ct),
            await outsider.Resume(plan.Id, new ResumePlanRequest(), Ct),
            await outsider.Cancel(plan.Id, new PlanCancelRequest("x"), Ct),
            await outsider.Edit(plan.Id, new EditPlanRequest(plan.Version, [skip]), Ct),
            await outsider.Retry(plan.Id, "t1", new RetryPlanTaskRequest(), Ct),
            await outsider.Complete(plan.Id, "t1", new CompletePlanTaskRequest("x"), Ct),
            await outsider.Skip(plan.Id, "t1", new PlanReasonRequest("x"), Ct),
            await outsider.Verify(plan.Id, "t1", new VerifyPlanTaskRequest("approve"), Ct)
        ];

        Assert.All(results, result => Assert.IsType<NotFoundResult>(result));
        var listed = Assert.IsType<OkObjectResult>(await outsider.List(null, "all", cancellationToken: Ct));
        Assert.Empty(Assert.IsType<PlanListResponse>(listed.Value).Items);
        Assert.Equal(plan.Version, (await store.GetAsync(Tenant, plan.Id, Ct))!.Version);
    }

    [Fact]
    public async Task RedoingADoneTaskKeepsWhatItWroteAndHoldsItsDependents()
    {
        var runId = Guid.NewGuid();
        var (store, plan) = await PlanWithAsync(
            Work("t1", PlanTaskStatus.Done) with
            {
                Attempts = [Attempt(runId, open: false)],
                Outputs = new PlanTaskOutputs("first answer"),
                EffectsDone = [new PlanTaskEffect("send_mail", "sent", runId, Now)]
            },
            Work("t2", PlanTaskStatus.Ready, "t1"));

        var result = await Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage)
            .Retry(plan.Id, "t1", new RetryPlanTaskRequest(), Ct);

        Assert.Equal(200, Status(result));
        var stored = (await store.GetAsync(Tenant, plan.Id, Ct))!;
        var task = stored.FindTask("t1")!;
        Assert.Equal(PlanTaskStatus.Ready, task.Status);
        Assert.Equal(0, task.AttemptsSpent);
        Assert.Null(task.Outputs);
        Assert.Single(task.EffectsDone);
        Assert.Equal(PlanTaskStatus.Pending, stored.FindTask("t2")!.Status);
        Assert.Equal(WorkPlanStatus.Running, stored.Status);
        Assert.Contains(await store.ListEventsAsync(Tenant, plan.Id, 0, 50, Ct), e => e.Kind == PlanEventKind.TaskRetried);
    }

    [Fact]
    public async Task RedoingARunningTaskStopsItsRun()
    {
        var runId = Guid.NewGuid();
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Running) with { Attempts = [Attempt(runId, open: true)] });
        var runs = new Mock<IRunStore>();
        runs.Setup(r => r.GetAsync(new AgentRunId(runId), Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(
            new AgentRun(new AgentRunId(runId), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Running, "hi", Tenant, Now));
        var cancellations = new Mock<IRunCancellationStore>();
        var owner = new PlansController(Mock.Of<IAgentRegistry>(), NullLogger<PlansController>.Instance, store,
            runStore: runs.Object, cancellations: cancellations.Object)
        {
            ControllerContext = As(Owner, Tenant, LariPermissions.PlansRead, LariPermissions.PlansManage)
        };

        Assert.Equal(200, Status(await owner.Retry(plan.Id, "t1", new RetryPlanTaskRequest(), Ct)));

        cancellations.Verify(c => c.RequestCancellationAsync(new AgentRunId(runId), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RedoingWithChangesWaitsForApprovalWhenTheEditorMayNotApprove()
    {
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Done));

        var result = await Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage)
            .Retry(plan.Id, "t1", new RetryPlanTaskRequest(new PlanTaskChangesRequest { Instructions = "Write it again" }), Ct);

        Assert.Equal(200, Status(result));
        var stored = (await store.GetAsync(Tenant, plan.Id, Ct))!;
        Assert.Equal(WorkPlanStatus.AwaitingApproval, stored.Status);
        Assert.Equal("Write it again", stored.FindTask("t1")!.Instructions);
    }

    [Fact]
    public async Task ATaskOfAFinishedPlanCannotBeRedone()
    {
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Done));
        var finished = (await store.TryUpdateAsync(plan with { Status = WorkPlanStatus.Completed }, plan.Version, Ct))!;

        var result = await Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage)
            .Retry(plan.Id, "t1", new RetryPlanTaskRequest(), Ct);

        Assert.Equal(409, Status(result));
        Assert.Equal(finished.Version, (await store.GetAsync(Tenant, plan.Id, Ct))!.Version);
    }

    [Fact]
    public async Task AnEditThatMakesADependencyCycleIsRefused()
    {
        var (store, plan) = await PlanWithAsync(Work("t1", PlanTaskStatus.Ready), Work("t2", PlanTaskStatus.Pending, "t1"));
        var close = new PlanOperationRequest("set_dependencies", "t1") { DependsOn = ["t2"] };

        var result = await Controller(store, Owner, LariPermissions.PlansRead, LariPermissions.PlansManage)
            .Edit(plan.Id, new EditPlanRequest(plan.Version, [close]), Ct);

        Assert.Equal(422, Status(result));
        Assert.Equal(plan.Version, (await store.GetAsync(Tenant, plan.Id, Ct))!.Version);
    }

    private sealed class OnlyOpusAdvises : IAdvisorModelRules
    {
        public bool CanAdvise(string advisorModel, string? executorModel) => advisorModel == "claude-opus-5-5";
    }
}
