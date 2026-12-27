using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Runtime.Plans.InMemory;
using Lari.AI.Runtime.Plans.Planning;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Planning;

/// <summary>The planner validates what the model writes and asks for corrections.</summary>
public sealed class ModelPlanPlannerTests
{
    private static ModelPlanPlanner Planner(PlanTestKit.Model model)
        => new(new InMemoryWorkPlanStore(), new InMemoryPlanSettingsStore(), model, PlanTestKit.Agents(), new PlanTestKit.Access());

    private static PlanRequest Request => new("t1", "u1", "Write two texts.");

    [Fact]
    public async Task ACycle_IsSentBack_AndCorrectedOnTheSecondRound()
    {
        var model = new PlanTestKit.Model(
            PlanTestKit.Plan(PlanTestKit.Task("t1", "\"t2\""), PlanTestKit.Task("t2", "\"t1\"")),
            PlanTestKit.Plan(PlanTestKit.Task("t1"), PlanTestKit.Task("t2", "\"t1\"")));

        var plan = await Planner(model).CreatePlanAsync(Request, TestContext.Current.CancellationToken);

        // Read-only agents and an estimate under the automatic limit: no approval.
        Assert.Equal(WorkPlanStatus.Running, plan.Status);
        Assert.Empty(plan.Problems);
        Assert.Equal(2, model.Calls.Count);
        Assert.Contains("cycle", model.Calls[1].Messages[^1].Text, StringComparison.Ordinal);
        Assert.Equal(PlanConstants.DefaultPlannerModel, model.Calls[0].Options!.ModelId);
        Assert.Equal(ReasoningEffort.High, model.Calls[0].Options!.Reasoning!.Effort);
    }

    [Fact]
    public async Task ACycleThatStays_IsADraft_ThatNoSchedulerRuns()
    {
        var cycle = PlanTestKit.Plan(PlanTestKit.Task("t1", "\"t2\""), PlanTestKit.Task("t2", "\"t1\""));
        var model = new PlanTestKit.Model(cycle, cycle, cycle);
        var store = new InMemoryWorkPlanStore();
        var planner = new ModelPlanPlanner(store, new InMemoryPlanSettingsStore(), model, PlanTestKit.Agents(), new PlanTestKit.Access());

        var plan = await planner.CreatePlanAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(WorkPlanStatus.Draft, plan.Status);
        Assert.Contains(plan.Problems, p => p.Code == "cycle");
        Assert.Equal(3, model.Calls.Count);
        Assert.Empty(await store.ListRunnableAsync(DateTimeOffset.UtcNow, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task APlanThatStaysInvalid_IsADraftWithProblems_AfterTwoCorrections()
    {
        var bad = PlanTestKit.Plan(PlanTestKit.Task("t1", "\"t9\""));
        var model = new PlanTestKit.Model(bad, bad, bad);

        var plan = await Planner(model).CreatePlanAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(WorkPlanStatus.Draft, plan.Status);
        Assert.Contains(plan.Problems, p => p.Code == "unknown_dependency");
        Assert.Equal(3, model.Calls.Count);
    }
}
