using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Plans.InMemory;
using Lari.AI.Runtime.Plans.Tools;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Tools;

public sealed class PlanToolsTests
{
    private const string Tenant = "tenant-1";
    private const string Owner = "owner-1";

    private readonly InMemoryWorkPlanStore _store = new();
    private readonly InMemoryPlanSettingsStore _settings = new();
    private readonly InMemoryAgentRegistry _agents = new();
    private readonly InMemoryToolRegistry _registry = new();
    private readonly Dictionary<AgentRunId, AgentRun> _runs = [];
    private readonly Mock<IRunStore> _runStore = new();
    private readonly AgentDefinition _planner;
    private readonly AgentDefinition _worker;
    private readonly PlanModelTools _tools;

    public PlanToolsTests()
    {
        _planner = Agent("planner");
        _worker = Agent("worker");
        _runStore.Setup(s => s.GetAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((AgentRunId id, string _, CancellationToken _) => ValueTask.FromResult(_runs.GetValueOrDefault(id)));
        var access = new Mock<IAgentAccessPolicy>();
        access.Setup(a => a.CanRunAsync(It.IsAny<AgentDefinition>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(true));
        _tools = new PlanModelTools(_store, _settings, _runStore.Object, _agents, access.Object, _registry);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AgentDefinition Agent(string name, bool allowPlans = false)
    {
        var agent = new AgentDefinition
        {
            Id = AgentId.Create(),
            VersionId = AgentVersionId.Create(),
            Name = name,
            Description = name + " agent",
            TenantId = Tenant,
            AllowPlans = allowPlans
        };
        _agents.Register(agent);
        return agent;
    }

    private ToolInvocationContext Run(AgentDefinition agent, AgentRunId? id = null, string user = Owner)
    {
        var runId = id ?? AgentRunId.Create();
        _runs[runId] = new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Running, "input", Tenant, DateTimeOffset.UtcNow);
        return new ToolInvocationContext("call", "tool", "{}", runId, Tenant) { UserId = user };
    }

    // A running plan with two tasks; the first one has a run.
    private async Task<(WorkPlan Plan, ToolInvocationContext Context)> RunningTaskAsync()
    {
        var context = Run(_worker);
        var now = DateTimeOffset.UtcNow;
        var check = DoneCheck.Artifact("A file", PlanArtifactKind.File);
        var plan = new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Plan", "Goal", _planner.Id.Value, now)
        {
            Tasks =
            [
                new PlanTask("t1", "First", "Do one.", PlanAssignee.Agent(_worker.Id.Value)) { DoneWhen = [check] },
                new PlanTask("t2", "Secret second", "Do two.", PlanAssignee.Agent(_worker.Id.Value)) { DoneWhen = [check], DependsOn = ["t1"] }
            ]
        }.Submit(requiresApproval: false, now);
        plan = plan.WithTask(plan.FindTask("t1")!.StartRun(context.RunId.Value, now), now);
        return (await _store.CreateAsync(plan, Ct), context);
    }

    [Fact]
    public async Task PlanStartAnswersWithTheLinkOfThePlanScreen()
    {
        var context = Run(Agent("asker", allowPlans: true));
        var planner = new Mock<IPlanPlanner>();
        planner.Setup(p => p.CreatePlanAsync(It.IsAny<PlanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkPlan("plan-1", Tenant, Owner, "Plan", "Goal", _planner.Id.Value, DateTimeOffset.UtcNow));
        var tool = new PlanStartTool(planner.Object, _runStore.Object, _agents, _settings);

        var answer = await tool.Start(context, "Do a long piece of work.", cancellationToken: Ct);

        Assert.Contains("/plans/plan-1", answer);
    }

    [Fact]
    public async Task AssigneeReadsAndWritesOnlyItsOwnTask()
    {
        var (plan, context) = await RunningTaskAsync();
        var (other, _) = await RunningTaskAsync();

        var own = await _tools.Read(context, cancellationToken: Ct);
        Assert.Contains("Task t1", own);
        Assert.DoesNotContain("Secret second", own);
        Assert.Contains("not_found", await _tools.Read(context, taskId: "t2", cancellationToken: Ct));
        Assert.Contains("not_found", await _tools.Read(context, planId: other.Id, cancellationToken: Ct));
        Assert.Contains("not_found", await _tools.Read(context with { UserId = "someone-else" }, cancellationToken: Ct));

        await _tools.Note(context, "half way", Ct);
        await _tools.Report(context, "Delivered.", [new PlanArtifactInput { Kind = "file", Id = "f1" }], cancellationToken: Ct);

        var task = (await _store.GetAsync(Tenant, plan.Id, Ct))!.FindTask("t1")!;
        Assert.Equal("Delivered.", task.Outputs!.Summary);
        Assert.Equal("half way", Assert.Single(task.Notes).Text);
        // Reporting never finishes the task.
        Assert.Equal(PlanTaskStatus.Running, task.Status);
    }

    [Fact]
    public async Task ReportWithoutAPlanTaskIsRefused()
    {
        Assert.Contains("no_plan_task", await _tools.Report(Run(_worker), "Done.", cancellationToken: Ct));
        Assert.Contains("no_plan_task", await _tools.Note(Run(_worker), "note", Ct));
    }

    [Fact]
    public async Task ReadCutsALongPlanAndSaysSo()
    {
        var now = DateTimeOffset.UtcNow;
        var context = Run(_planner);
        var plan = await _store.CreateAsync(new WorkPlan(WorkPlan.NewId(), Tenant, Owner, "Plan", "Goal", _planner.Id.Value, now)
        {
            Tasks = [.. Enumerable.Range(1, 100).Select(i => new PlanTask($"t{i}", new string('x', 80), "Do it.", PlanAssignee.Self))]
        }, Ct);

        var text = await _tools.Read(context, plan.Id, cancellationToken: Ct);

        Assert.True(text.Length <= 6000);
        Assert.Contains("[cut:", text);
        Assert.Contains("not_found", await _tools.Read(Run(_worker), plan.Id, cancellationToken: Ct));
    }

    [Fact]
    public async Task CreateStoresOnlyAValidPlanAndWaitsForApproval()
    {
        await _settings.TrySaveAsync(new PlanSettings(Tenant, new PlanLimits(), PlanApprovalMode.Always), Ct);
        var context = Run(_planner);
        PlanTaskInput Draft(params PlanDoneCheckInput[] checks) => new()
        {
            Id = "t1", Title = "Write", Instructions = "Write it.",
            Assignee = new PlanAssigneeInput { Kind = "agent", AgentId = _worker.Id.Value.ToString() },
            DoneWhen = checks
        };

        Assert.Contains("missing_done_check", await _tools.Create(context, "Title", "Goal", [Draft()], cancellationToken: Ct));
        Assert.Empty(await _store.ListAsync(new WorkPlanQuery(Tenant), Ct));

        var answer = await _tools.Create(context, "Title", "Goal", [Draft(new PlanDoneCheckInput { Kind = "artifact", ArtifactKind = "file" })], cancellationToken: Ct);

        Assert.Contains("AwaitingApproval", answer);
        var plan = Assert.Single(await _store.ListAsync(new WorkPlanQuery(Tenant), Ct));
        Assert.Equal(_planner.Id.Value, plan.PlannerAgentId);

        // Another agent cannot change it.
        var op = new PlanOperationInput { Op = "skip_task", TaskId = "t1", Reason = "no" };
        Assert.Contains("not_found", await _tools.Update(Run(_worker), plan.Id, plan.Version, "because", [op], Ct));
    }

    [Fact]
    public async Task UpdateThatChangesMostTasksAsksForApprovalAgain()
    {
        var (plan, _) = await RunningTaskAsync();

        var answer = await _tools.Update(
            Run(_planner), plan.Id, plan.Version, "Narrow it.",
            [new PlanOperationInput { Op = "edit_task", TaskId = "t2", Instructions = "Do less." }], Ct);

        Assert.Contains("AwaitingApproval", answer);
        Assert.Equal(1, (await _store.GetAsync(Tenant, plan.Id, Ct))!.ReplanCount);
    }

    [Fact]
    public async Task PlanStartNeedsAllowPlans()
    {
        var planner = new Mock<IPlanPlanner>();
        var tool = new PlanStartTool(planner.Object, _runStore.Object, _agents, _settings);

        Assert.Contains("plans_not_allowed", await tool.Start(Run(_worker), "Goal", cancellationToken: Ct));
        planner.VerifyNoOtherCalls();
    }

    [Fact]
    public void PlanStartIsListedExactlyWhenTheAgentAllowsPlans()
    {
        var off = Agent("off");
        var on = off with { AllowPlans = true };

        Assert.DoesNotContain(off.Tools, t => t.Name == AgentDefinition.PlanStartToolName);
        var listed = Assert.Single(on.Tools, t => t.Name == AgentDefinition.PlanStartToolName);
        // Offering the tool grants nothing: it still asks for the permission.
        Assert.Contains(LariPermissions.PlansManage, listed.RequiredPermissions);
        Assert.Empty((on with { AllowPlans = false }).Tools);
        Assert.Empty((off with { Tools = [listed] }).Tools);
    }
}
