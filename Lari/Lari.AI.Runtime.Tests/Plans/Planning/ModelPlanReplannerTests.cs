using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Runtime.Plans.Planning;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Planning;

/// <summary>A replan leaves finished tasks alone and asks for approval when it costs more.</summary>
public sealed class ModelPlanReplannerTests
{
    private static PlanTask Task(string id, PlanTaskStatus status) => new(id, id, "Write it.", PlanAssignee.Agent(PlanTestKit.Writer))
    {
        Status = status,
        DoneWhen = [DoneCheck.Artifact("A file", PlanArtifactKind.File)],
        EstimatedUsd = 0.5m
    };

    private static WorkPlan Plan => new("p1", "t1", "u1", "Plan", "Write.", Guid.NewGuid(), DateTimeOffset.UnixEpoch)
    {
        Status = WorkPlanStatus.Running,
        Tasks = [Task("t1", PlanTaskStatus.Done), Task("t2", PlanTaskStatus.Failed)],
        EstimatedUsd = 1m,
        ApprovedEstimateUsd = 1m
    };

    private static readonly PlanReplanCause[] Causes = [new(PlanReplanTrigger.TaskFailed, "No file.", "t2")];

    private static string Edit(string taskId, decimal estimate) => $$"""
        {"reason":"Clearer instructions.","operations":[{"op":"edit_task","taskId":"{{taskId}}","reason":"","tasks":[],"title":"",
         "instructions":"Write it to a file.","doneWhen":[],"assignee":{"kind":"none","agentId":"","role":""},"dependsOn":[],
         "estimatedUsd":{{estimate}}}]}
        """;

    private static ModelPlanReplanner Replanner(PlanTestKit.Model model) => new(model, PlanTestKit.Agents(), new PlanTestKit.Access());

    [Fact]
    public async System.Threading.Tasks.Task ADoneTask_IsNeverChanged()
    {
        var model = new PlanTestKit.Model(Edit("t1", 0), Edit("t2", 0));

        var replan = await Replanner(model).ReplanAsync(Plan, Causes, TestContext.Current.CancellationToken);

        Assert.Equal("t2", Assert.Single(replan.Operations).TaskId);
        Assert.Equal(2, model.Calls.Count);
    }

    [Fact]
    public async System.Threading.Tasks.Task AChangeThatMakesACycle_IsSentBack()
    {
        var plan = Plan with { Tasks = [.. Plan.Tasks, Task("t3", PlanTaskStatus.Pending) with { DependsOn = ["t2"] }] };
        var cycle = Edit("t2", 0).Replace("\"op\":\"edit_task\"", "\"op\":\"set_dependencies\"", StringComparison.Ordinal)
            .Replace("\"dependsOn\":[]", "\"dependsOn\":[\"t3\"]", StringComparison.Ordinal);
        var model = new PlanTestKit.Model(cycle, Edit("t2", 0));

        var replan = await Replanner(model).ReplanAsync(plan, Causes, TestContext.Current.CancellationToken);

        Assert.Equal(PlanOperationKind.EditTask, Assert.Single(replan.Operations).Kind);
        Assert.Contains("cycle", model.Calls[1].Messages[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async System.Threading.Tasks.Task ACostAboveTheApproved_NeedsANewApproval()
    {
        var replan = await Replanner(new PlanTestKit.Model(Edit("t2", 3))).ReplanAsync(Plan, Causes, TestContext.Current.CancellationToken);

        Assert.True(replan.RequiresApproval);
    }

    [Fact]
    public async System.Threading.Tasks.Task TheReasonIsAskedForInTheReportLanguage_WithTitles()
    {
        var model = new PlanTestKit.Model(Edit("t2", 0));
        var replanner = new ModelPlanReplanner(model, PlanTestKit.Agents(), new PlanTestKit.Access(),
            scheduling: new Lari.AI.Runtime.Plans.Scheduling.PlanSchedulingOptions { ReportLanguage = "pt-BR" });

        await replanner.ReplanAsync(Plan, Causes, TestContext.Current.CancellationToken);

        var system = model.Calls[0].Messages[0].Text;
        Assert.Contains("Brazilian Portuguese", system);
        Assert.Contains("never by its id", system);
    }
}
