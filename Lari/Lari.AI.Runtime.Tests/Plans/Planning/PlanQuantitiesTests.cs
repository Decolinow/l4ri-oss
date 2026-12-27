using Lari.AI.Core.Plans.Domain;
using Lari.AI.Runtime.Plans.Planning;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Planning;

/// <summary>A count the request states is never replaced or dropped by the planner.</summary>
public sealed class PlanQuantitiesTests
{
    [Theory]
    [InlineData("Lista com 10 frutas", "Exatamente 3 frutas", 1)]
    [InlineData("Lista com 10 frutas", "Pelo menos 10 frutas", 0)]
    [InlineData("Lista com 10 frutas", "Texto em portugues", 0)]
    public void AReplacedCountIsAProblem(string request, string criterion, int problems)
        => Assert.Equal(problems, PlanQuantities.Replaced(request, [criterion]).Count());

    [Fact]
    public void AnEditThatDropsTheCountIsAProblem()
    {
        var task = new PlanTask("t1", "Listar", "Liste.", PlanAssignee.Self)
        {
            DoneWhen = [DoneCheck.Rubric("Tem 10 frutas")]
        };
        var plan = new WorkPlan("p", "t", "u", "Plano", "Liste frutas.", Guid.NewGuid(), DateTimeOffset.UnixEpoch) { Tasks = [task] };

        var loose = PlanQuantities.Loosened(plan,
            [new PlanOperation(PlanOperationKind.EditTask, "t1") { DoneWhen = [DoneCheck.Rubric("Tem algumas frutas")] }]);

        Assert.Equal("t1", Assert.Single(loose).TaskId);
    }
}
