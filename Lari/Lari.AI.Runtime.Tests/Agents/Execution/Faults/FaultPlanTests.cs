using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

public sealed class FaultPlanTests
{
    [Fact]
    public void Check_ThrowsOnlyOnTheConfiguredNthCallOfAMember()
    {
        var plan = new FaultPlan().FailOn("Publish", 2);

        plan.Check("Publish", CancellationToken.None);
        var thrown = Assert.Throws<InvalidOperationException>(() => plan.Check("Publish", CancellationToken.None));
        plan.Check("Publish", CancellationToken.None);

        Assert.Equal("injected", thrown.Message);
        Assert.Equal(3, plan.CallsOf("Publish"));
    }

    [Fact]
    public void Check_CountsEachMemberSeparately()
    {
        var plan = new FaultPlan().FailOn("Complete", 1, new TimeoutException("custom"));

        plan.Check("Publish", CancellationToken.None);
        plan.Check("Publish", CancellationToken.None);

        Assert.Throws<TimeoutException>(() => plan.Check("Complete", CancellationToken.None));
    }

    [Fact]
    public void Check_WithTheSwitchOn_ThrowsWhenTheTokenIsCancelled()
    {
        var plan = new FaultPlan().ThrowWhenTokenIsCancelled(true);
        using var source = new CancellationTokenSource();

        plan.Check("Complete", source.Token);
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => plan.Check("Complete", source.Token));
    }

    [Fact]
    public void Check_WithTheSwitchOff_IgnoresACancelledToken()
    {
        var plan = new FaultPlan();
        using var source = new CancellationTokenSource();
        source.Cancel();

        plan.Check("Complete", source.Token);
    }
}
