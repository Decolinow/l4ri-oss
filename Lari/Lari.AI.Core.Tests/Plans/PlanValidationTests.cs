using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Plans;

public sealed class PlanValidationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Agent = Guid.NewGuid();

    private static PlanTask Task(string id, params string[] dependsOn)
        => new(id, "Title", "Do it", PlanAssignee.Agent(Agent))
        {
            DependsOn = dependsOn,
            DoneWhen = [DoneCheck.Rubric("Good", new OutcomeCriterion("accurate"))],
            EstimatedUsd = 1
        };

    private static WorkPlan Plan(params PlanTask[] tasks)
        => new(WorkPlan.NewId(), "tenant", "user", "Plan", "Goal", Guid.NewGuid(), T0) { Tasks = tasks };

    private static string[] Codes(WorkPlan plan, PlanValidationContext? context = null)
        => PlanValidator.Validate(plan, context).Select(p => p.Code).Distinct().ToArray();

    [Fact]
    public void AGoodPlanHasNoProblem() => Assert.Empty(PlanValidator.Validate(Plan(Task("a"), Task("b", "a"))));

    [Fact]
    public void CyclesAndUnknownDependenciesAreRefused()
    {
        var problems = PlanValidator.Validate(Plan(Task("a", "c"), Task("b", "a"), Task("c", "b"), Task("d", "c")));

        Assert.Equal(["a", "b", "c"], problems.Where(p => p.Code == "cycle").Select(p => p.TaskId!).Order());
        Assert.Equal(["unknown_dependency"], Codes(Plan(Task("a", "zz"))));
        Assert.Equal(["self_dependency"], Codes(Plan(Task("a", "a"))));
    }

    [Fact]
    public void ATaskNeedsACheckableCriterion()
    {
        Assert.Equal(["missing_done_check"], Codes(Plan(Task("a") with { DoneWhen = [] })));
        Assert.Equal(["invalid_done_check"], Codes(Plan(Task("a") with { DoneWhen = [DoneCheck.Rubric("empty")] })));
    }

    [Fact]
    public void AToolCheckMustUseAReadOnlyTool()
    {
        var plan = Plan(Task("a") with { DoneWhen = [DoneCheck.ToolCheck("sent", "send_email", "{}", "$.id")] });

        Assert.Equal(["invalid_done_check"], Codes(plan, new PlanValidationContext { RiskOfTool = _ => ToolRisk.Write }));
        Assert.Empty(Codes(plan, new PlanValidationContext { RiskOfTool = _ => ToolRisk.ReadOnly }));
    }

    [Fact]
    public void LimitsCostsAndIdsAreChecked()
    {
        var one = new PlanLimits { MaxTasks = 1 };
        Assert.Equal(["too_many_tasks"], Codes(Plan(Task("a"), Task("b")) with { Limits = one }));
        Assert.Equal(["cost_over_limit"], Codes(Plan(Task("a") with { EstimatedUsd = 25 })));
        Assert.Equal(["no_tasks"], Codes(Plan()));
        Assert.Equal(["duplicate_id"], Codes(Plan(Task("a"), Task("a"))));
        Assert.Equal(["invalid_id"], Codes(Plan(Task("A 1"))));
    }

    [Fact]
    public void TheOwnerMustBeAllowedToUseTheAssignee()
    {
        Assert.Equal(["assignee_not_allowed"], Codes(Plan(Task("a")), new PlanValidationContext { CanUseAgent = _ => false }));
        Assert.Equal(["invalid_assignee"], Codes(Plan(Task("a") with { Assignee = PlanAssignee.Self })));
        Assert.Empty(Codes(Plan(Task("a") with { Assignee = PlanAssignee.Self }) with { RequestingAgentId = Agent }));
    }

    [Fact]
    public void SplitsGoAtMostTwoLevelsDeep()
    {
        var plan = Plan(
            Task("a"),
            Task("b") with { ParentTaskId = "a" },
            Task("c") with { ParentTaskId = "b" },
            Task("d") with { ParentTaskId = "c" });

        Assert.Equal("d", Assert.Single(PlanValidator.Validate(plan), p => p.Code == "split_depth").TaskId);
    }

    [Fact]
    public void DefaultsAreInRangeAndCappedByTheCeiling()
    {
        Assert.Null(new PlanLimits().Validate());
        Assert.Null(PlanLimits.Maximum.Validate());
        Assert.NotNull((new PlanLimits { MaxParallelTasks = 11 }).Validate());

        var options = new PlanOptions { Ceiling = PlanLimits.Maximum with { MaxPlanCostUsd = 5 } };
        var effective = PlanSettings.Effective("tenant", null, options);
        Assert.Equal(5, effective.Defaults.MaxPlanCostUsd);
        Assert.Equal(PlanApprovalMode.WhenRisky, effective.ApprovalMode);
        Assert.Equal((20m, TimeSpan.FromHours(24), 2m),
            (new PlanLimits().MaxPlanCostUsd, new PlanLimits().MaxPlanDuration, new PlanLimits().AutoApproveUnderUsd));
    }

    [Theory]
    [InlineData(PlanApprovalMode.Always, false, 1, true)]
    [InlineData(PlanApprovalMode.Never, true, 100, false)]
    [InlineData(PlanApprovalMode.WhenRisky, false, 2, false)]
    [InlineData(PlanApprovalMode.WhenRisky, true, 1, true)]
    [InlineData(PlanApprovalMode.WhenRisky, false, 3, true)]
    public void ApprovalFollowsTheMode(PlanApprovalMode mode, bool writes, int estimate, bool expected)
        => Assert.Equal(expected, PlanApprovalPolicy.RequiresApproval(mode, writes, false, estimate, 2));

    [Fact]
    public void EditingNeverTouchesStartedOrDoneTasks()
    {
        var running = Plan(Task("a"), Task("b", "a")).Submit(requiresApproval: false, T0);
        running = running.WithTask(running.Tasks[0].StartRun(Guid.NewGuid(), T0), T0);

        var result = PlanEditor.Apply(running,
        [
            new PlanOperation(PlanOperationKind.EditTask, "b") { Title = "New" },
            new PlanOperation(PlanOperationKind.SkipTask, "a") { Reason = "no" }
        ], T0);

        Assert.False(result.Succeeded);
        Assert.Equal("task_not_editable", Assert.Single(result.Problems).Code);
        Assert.Same(running, result.Plan);
    }

    [Fact]
    public void SplittingRewiresDependentsAndInheritsDependencies()
    {
        var plan = Plan(Task("a"), Task("b", "a"), Task("c", "b")).Submit(requiresApproval: false, T0);

        var result = PlanEditor.Apply(plan,
            [new PlanOperation(PlanOperationKind.SplitTask, "b") { Subtasks = [Task("b1"), Task("b2", "b1")] }], T0);

        Assert.True(result.Succeeded);
        Assert.Equal(PlanTaskStatus.Skipped, result.Plan.FindTask("b")!.Status);
        Assert.Equal(["a"], result.Plan.FindTask("b1")!.DependsOn);
        Assert.Equal(["b1", "b2"], result.Plan.FindTask("c")!.DependsOn);
        Assert.Equal("b", result.Plan.FindTask("b2")!.ParentTaskId);
        Assert.Equal(PlanTaskStatus.Pending, result.Plan.FindTask("b1")!.Status);
    }

    [Fact]
    public void AnInvalidResultChangesNothingAndLimitsNeedAPerson()
    {
        var plan = Plan(Task("a"), Task("b", "a"));

        var cycle = PlanEditor.Apply(plan, [new PlanOperation(PlanOperationKind.SetDependencies, "a") { DependsOn = ["b"] }], T0);
        var raise = new PlanOperation(PlanOperationKind.SetLimits) { Limits = new PlanLimits { MaxPlanCostUsd = 50 } };

        Assert.Contains(cycle.Problems, p => p.Code == "cycle");
        Assert.Equal("limits_not_allowed", PlanEditor.Apply(plan, [raise], T0).Problems[0].Code);
        Assert.Equal(50, PlanEditor.Apply(plan, [raise], T0, allowLimits: true).Plan.Limits.MaxPlanCostUsd);
    }

    [Fact]
    public void EveryLimitOutOfRangeIsReported()
    {
        var problems = new PlanLimits { MaxPlanCostUsd = 0, MaxTasks = 0, AutoApproveUnderUsd = 51 }.Problems();

        Assert.Equal(3, problems.Count);
    }
}
