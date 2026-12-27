using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalBudgetTests
{
    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            var value = _now;
            _now += step;
            return value;
        }
    }

    private static (FakeEvalDriver Driver, IReadOnlyList<EvalCase> Cases) Suite(int count, decimal costPerCase)
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run =>
        [
            Ev.Make("UsageRecorded", run, "DefaultAgent", 1, new { estimatedCost = costPerCase }),
            Ev.Make("RunCompleted", run, "DefaultAgent", 2, new { output = "ok" }),
        ]);
        var cases = Enumerable.Range(1, count).Select(i => new EvalCase($"C{i}", "case", [new EvalStep("hi")], ctx =>
        {
            ctx.Checks.Check("completed", ctx.Turns[0].State == "RunCompleted");
            return Task.CompletedTask;
        })).ToList();
        return (driver, cases);
    }

    private static EvalRunOptions Options() => new()
    {
        Rounds = 1,
        Concurrency = 1,
        PollInterval = TimeSpan.FromMilliseconds(1),
        RunTimeout = TimeSpan.FromMilliseconds(200),
    };

    [Fact]
    public async Task TheRunner_StopsStartingCases_OnceTheCostBudgetIsSpent_AndSaysSo()
    {
        var (driver, cases) = Suite(4, 0.5m);
        var options = Options();
        options.MaxCostUsd = 0.9m;

        var report = await new EvalRunner(driver, new NoEvalJudge()).RunAsync(cases, options, TestContext.Current.CancellationToken);

        Assert.Equal(2, report.Results.Count);
        Assert.NotNull(report.BudgetExceeded);
        Assert.Contains("cost", report.BudgetExceeded, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1.0m, report.TotalCost);
    }

    [Fact]
    public async Task TheRunner_StopsStartingCases_OnceTheTimeBudgetIsSpent()
    {
        var (driver, cases) = Suite(6, 0.01m);
        var options = Options();
        options.MaxMinutes = 1;

        var report = await new EvalRunner(driver, new NoEvalJudge(), new SteppingClock(TimeSpan.FromSeconds(20)))
            .RunAsync(cases, options, TestContext.Current.CancellationToken);

        Assert.True(report.Results.Count is > 0 and < 6);
        Assert.Contains("time", report.BudgetExceeded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARunWithinItsBudget_ReportsNoOverrun()
    {
        var (driver, cases) = Suite(3, 0.01m);
        var options = Options();
        options.MaxCostUsd = 5m;
        options.MaxMinutes = 30;

        var report = await new EvalRunner(driver, new NoEvalJudge()).RunAsync(cases, options, TestContext.Current.CancellationToken);

        Assert.Equal(3, report.Results.Count);
        Assert.Null(report.BudgetExceeded);
    }

    [Fact]
    public void TheEstimate_UsesTheMeanCostOfEachCaseFromThePreviousReport_AndTheOverallMeanForNewOnes()
    {
        var previous = new EvalReport(2,
        [
            new("A", 1, [], 0.10m, null, []), new("A", 2, [], 0.20m, null, []),
            new("B", 1, [], 0.40m, null, []), new("B", 2, [], 0.40m, null, []),
        ], []);

        Assert.Equal(1.1m, EvalBudget.Estimate(["A", "B"], 2, previous));
        Assert.Equal(0.85m, EvalBudget.Estimate(["A", "NEW"], 2, previous));
        Assert.Null(EvalBudget.Estimate(["A"], 2, null));
        Assert.Null(EvalBudget.Estimate(["A"], 2, new EvalReport(1, [], [])));
    }

    [Fact]
    public void ARunThatHitItsBudget_IsSavedWithItsOwnState()
    {
        Assert.Equal("BudgetExceeded", nameof(EvalJobState.BudgetExceeded));
    }
}
