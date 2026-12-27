using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalDashboardBuilderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static EvalCaseResult Result(string id, int round, bool pass, decimal cost = 0.01m)
        => new(id, round, [new EvalCheck("completed", pass, "")], cost, null, []);

    private static EvalRunRecord Run(string id, string? version, DateTimeOffset at, params EvalCaseResult[] results)
        => new(id, "t", "u", "Completed", 2, [], at, at.AddMinutes(1), null, version, new EvalReport(2, results, []));

    private static EvalFeedback Rated(EvalRating rating, string agent, string[] reasons, DateTimeOffset at)
        => new(Guid.NewGuid().ToString("N"), "t", "u", "s", Guid.NewGuid().ToString("N"), null, rating, reasons, null, agent, [], null, at, null);

    [Fact]
    public void TheDashboard_RatesVersionsCasesAndFlakinessFromTheReports()
    {
        var runs = new[]
        {
            Run("a", "v1", Now.AddDays(-3), Result("C1", 1, true), Result("C1", 2, false), Result("C2", 1, false)),
            Run("b", "v2", Now.AddDays(-1), Result("C1", 1, true), Result("C1", 2, true), Result("C2", 1, true)),
        };

        var dashboard = EvalDashboardBuilder.Build(runs, [], Now.AddDays(-7), Now);

        Assert.Equal(2, dashboard.Runs);
        Assert.Equal(6, dashboard.Executions);
        Assert.Equal(["v1", "v2"], dashboard.Versions.Select(v => v.Version));
        Assert.Equal([0.3333, 1.0], dashboard.Versions.Select(v => Math.Round(v.PassRate, 4)));
        var c1 = dashboard.Cases.Single(c => c.CaseId == "C1");
        Assert.True(c1.Flaky);
        Assert.Equal(0.75, c1.PassRate);
        Assert.Equal(0.5, dashboard.Cases.Single(c => c.CaseId == "C2").PassRate);
        Assert.True(dashboard.Cases.Single(c => c.CaseId == "C2").Flaky);
        Assert.Equal(2, dashboard.Failures.Single(f => f.Check == "completed").Count);
        Assert.Equal(0.06m, dashboard.TotalCost);
    }

    [Fact]
    public void TheDashboard_BoundsEachCaseRateAndFlagsTheCaseThatGotWorseInTheLatestRun()
    {
        var runs = new[]
        {
            Run("a", "v1", Now.AddDays(-3), Result("C1", 1, true), Result("C1", 2, true), Result("C2", 1, false), Result("C3", 1, true)),
            Run("b", "v2", Now.AddDays(-1), Result("C1", 1, true), Result("C1", 2, false), Result("C2", 1, true), Result("C3", 1, true)),
        };

        var dashboard = EvalDashboardBuilder.Build(runs, [], Now.AddDays(-7), Now);

        var c1 = dashboard.Cases.Single(c => c.CaseId == "C1");
        Assert.True(c1.Regressed);
        Assert.Equal(1.0, c1.PreviousPassRate);
        Assert.True(c1.Low < c1.PassRate && c1.PassRate < c1.High);
        Assert.False(dashboard.Cases.Single(c => c.CaseId == "C2").Regressed);
        var c3 = dashboard.Cases.Single(c => c.CaseId == "C3");
        Assert.False(c3.Regressed);
        Assert.True(c3.Low > 0.3 && c3.Low < 0.5 && c3.High == 1.0, $"{c3.Low}-{c3.High}");
        Assert.Equal((0d, 0d), EvalDashboardBuilder.Wilson(0, 0));
    }

    [Fact]
    public void TheDashboard_CountsRatingsByAgentReasonAndWeekAndIgnoresWhatIsOutsideThePeriod()
    {
        var feedback = new[]
        {
            Rated(EvalRating.Up, "Lari", [], Now.AddDays(-1)),
            Rated(EvalRating.Down, "Lari", ["wrong_language", "internal_names"], Now.AddDays(-1)),
            Rated(EvalRating.Down, "Marketing", ["wrong_language"], Now.AddDays(-2)),
            Rated(EvalRating.Down, "Lari", ["other"], Now.AddDays(-60)),
        };

        var dashboard = EvalDashboardBuilder.Build([], feedback, Now.AddDays(-7), Now);

        Assert.Equal((3, 1, 2), (dashboard.Feedback.Total, dashboard.Feedback.Up, dashboard.Feedback.Down));
        Assert.Equal(new EvalRatingCount("Lari", 1, 1), dashboard.Feedback.ByAgent[0]);
        Assert.Equal(2, dashboard.Feedback.ByReason.Single(r => r.Label == "wrong_language").Down);
        Assert.DoesNotContain(dashboard.Feedback.ByReason, r => r.Label == "other");
        Assert.NotEmpty(dashboard.Feedback.ByWeek);
    }

    [Fact]
    public void AnEmptyPeriod_GivesAnEmptyDashboardWithoutDividingByZero()
    {
        var dashboard = EvalDashboardBuilder.Build([], [], Now.AddDays(-7), Now);

        Assert.Equal(0, dashboard.PassRate);
        Assert.Empty(dashboard.Cases);
        Assert.Equal(0, dashboard.Feedback.Total);
    }
}
