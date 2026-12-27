using Lari.AI.Core.Evaluation.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalVarianceTests
{
    private static EvalCaseResult Result(string id, int round, bool pass)
        => new(id, round, [new EvalCheck("ok", pass, "")], 0.01m, null, []);

    [Fact]
    public void ACaseThatAlwaysPasses_IsStable_ACaseThatNeverPasses_IsBroken_AndAMixedOneIsUnstable()
    {
        var report = new EvalReport(4,
        [
            Result("S", 1, true), Result("S", 2, true), Result("S", 3, true), Result("S", 4, true),
            Result("B", 1, false), Result("B", 2, false), Result("B", 3, false), Result("B", 4, false),
            Result("U", 1, true), Result("U", 2, false), Result("U", 3, true), Result("U", 4, true),
        ], []);

        var byId = report.Summaries.ToDictionary(s => s.CaseId);

        Assert.Equal(EvalStability.Stable, byId["S"].Stability);
        Assert.Equal(EvalStability.Broken, byId["B"].Stability);
        Assert.Equal(EvalStability.Unstable, byId["U"].Stability);
        Assert.Equal(1.0, byId["S"].PassRate);
        Assert.Equal(0.0, byId["B"].PassRate);
        Assert.Equal(0.75, byId["U"].PassRate);
    }

    [Fact]
    public void TheWilsonInterval_WidensWithFewRounds_AndSuggestedRoundsReachANarrowEnoughInterval()
    {
        var few = new EvalReport(3, [Result("S", 1, true), Result("S", 2, true), Result("S", 3, true)], []).Summaries.Single();
        var many = new EvalReport(30, Enumerable.Range(1, 30).Select(i => Result("S", i, true)).ToList(), []).Summaries.Single();

        Assert.True(few.WilsonLow < many.WilsonLow);
        Assert.Equal(1.0, few.WilsonHigh);
        Assert.True(few.SuggestedRounds > few.Runs);
        Assert.Equal(many.Runs, many.SuggestedRounds);
        var (low, high) = EvalStatistics.Wilson(few.SuggestedRounds, few.SuggestedRounds);
        Assert.True(high - low <= 0.3);
    }

    [Fact]
    public void TheStatistics_HandleAnEmptySample()
    {
        Assert.Equal((0d, 0d), EvalStatistics.Wilson(0, 0));
        Assert.Equal(EvalStability.Broken, EvalStatistics.Classify(0, 0));
    }
}
