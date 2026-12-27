using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Plans.Planning;
using Lari.AI.Runtime.Plans.Scheduling;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Scheduling;

public sealed class PlanBriefingTests
{
    [Fact]
    public void TheBriefingCarriesTheReviewersCriteriaAndAsksForTheContentItself()
    {
        var task = new PlanTask("t1", "Caption", "Write it.", PlanAssignee.Agent(Guid.NewGuid()))
        {
            DoneWhen = [DoneCheck.Rubric("A good caption", new OutcomeCriterion("tone", "Warm and short"))]
        };
        var plan = new WorkPlan("p1", "t1", "u1", "Plan", "Goal", Guid.NewGuid(), DateTimeOffset.UnixEpoch) { Tasks = [task] };

        var text = PlanBriefing.Fresh(plan, task, "pt-BR");

        Assert.Contains("tone: Warm and short", text);
        Assert.Contains("Sua resposta final é a entrega", text);
        Assert.Contains("Your final answer is the deliverable", PlanBriefing.FollowUp(task));
    }

    [Theory]
    [InlineData("save_memory", ToolRisk.ReadOnly)]
    [InlineData("update_memory", ToolRisk.ReadOnly)]
    [InlineData("delete_memory", ToolRisk.Write)]
    public void WritingTheCallersOwnMemoriesDoesNotMakeAPlanRisky(string tool, ToolRisk expected)
    {
        var agent = new AgentDefinition
        {
            Id = new AgentId(Guid.NewGuid()), VersionId = AgentVersionId.Create(), Name = "a", Description = "a", TenantId = "t1",
            Tools = [new(tool, tool, []) { Risk = ToolRisk.Write }]
        };

        Assert.Equal(expected, PlanDirectory.RiskOf(agent, _ => null));
    }
}
