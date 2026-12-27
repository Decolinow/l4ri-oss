using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalCancelledCostTests
{
    [Fact]
    public async Task ACancelledRunStillReportsWhatItSpent()
    {
        var driver = new FakeEvalDriver();
        driver.Scripts.Add(run => [Ev.Make("UsageRecorded", run, "DefaultAgent", 1, new { estimatedCost = 0.02 })]);
        var waiting = new EvalCase("A-1", "never ends", [new EvalStep("hi")], _ => Task.CompletedTask);
        var options = new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(5), RunTimeout = TimeSpan.FromMinutes(1) };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
        EvalReport? partial = null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new EvalRunner(driver, new NoEvalJudge()).RunAsync([waiting], options, cancel.Token, cancelled: report => partial = report));

        Assert.NotNull(partial);
        Assert.Empty(partial.Results);
        Assert.Equal(0.02m, partial.TotalCost);
    }
}
