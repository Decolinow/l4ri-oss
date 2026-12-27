using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalJudgeCalibratorTests
{
    private sealed class ByAnswer(Func<string, int, EvalVerdict?> decide) : IEvalJudge
    {
        private readonly Dictionary<string, int> _calls = [];

        public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
        {
            _calls[answer] = _calls.GetValueOrDefault(answer) + 1;
            return Task.FromResult(decide(answer, _calls[answer]));
        }
    }

    private static EvalLabeledExample Ex(string id, bool expected) => new(id, "r", "q", id, expected);

    [Fact]
    public void Kappa_IsOneForFullAgreement_ZeroForChance_AndNegativeAgainstTheLabels()
    {
        Assert.Equal(1.0, EvalStatistics.CohenKappa(5, 0, 0, 5));
        Assert.Equal(0.0, EvalStatistics.CohenKappa(25, 25, 25, 25));
        Assert.Equal(-1.0, EvalStatistics.CohenKappa(0, 5, 5, 0));
        Assert.Null(EvalStatistics.CohenKappa(0, 0, 0, 0));
        Assert.Equal(1.0, EvalStatistics.CohenKappa(10, 0, 0, 0));
        Assert.Equal(0.0, EvalStatistics.CohenKappa(0, 10, 0, 0));
        Assert.Equal(0.6, EvalStatistics.CohenKappa(20, 5, 5, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => EvalStatistics.CohenKappa(-1, 0, 0, 0));
    }

    [Fact]
    public async Task ACalibration_CountsAgreementKappaAndNamesTheDisagreements()
    {
        var judge = new ByAnswer((answer, _) => new EvalVerdict(answer is "a" or "b" or "wrong-pass", "r", 0.01m));
        var examples = new[] { Ex("a", true), Ex("b", true), Ex("c", false), Ex("d", false), Ex("wrong-pass", false), Ex("wrong-fail", true) };

        var result = await EvalJudgeCalibrator.CalibrateAsync(judge, examples, "v3", TestContext.Current.CancellationToken);

        Assert.Equal("v3", result.RubricVersion);
        Assert.Equal(6, result.Judged);
        Assert.Equal(0, result.Unjudged);
        Assert.Equal(0.6667, result.Agreement);
        Assert.Equal(["wrong-pass", "wrong-fail"], result.Disagreements);
        Assert.Equal(0.06m, result.Cost);
        Assert.Equal(EvalStatistics.CohenKappa(2, 1, 1, 2), result.Kappa);
        Assert.Null(result.BudgetExceeded);
    }

    [Fact]
    public async Task AVerdictThatIsMissingOrFails_IsUnjudged_NotAnAgreement()
    {
        var judge = new ByAnswer((answer, _) => answer == "none" ? null : answer == "boom" ? throw new HttpRequestException() : new EvalVerdict(true, "r"));

        var result = await EvalJudgeCalibrator.CalibrateAsync(judge, [Ex("ok", true), Ex("none", true), Ex("boom", true)], "v1", TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Judged);
        Assert.Equal(2, result.Unjudged);
        Assert.Equal(1.0, result.Agreement);
    }

    [Fact]
    public async Task Repeats_DecideByMajority_ATieFails_AndADisagreeingExampleIsUnstable()
    {
        var judge = new ByAnswer((answer, call) => new EvalVerdict(answer == "flip" ? call == 1 : true, "r"));

        var result = await EvalJudgeCalibrator.CalibrateAsync(judge, [Ex("flip", true), Ex("steady", true)], "v1", TestContext.Current.CancellationToken, repeats: 2);

        Assert.Equal(["flip"], result.Unstable);
        Assert.Equal(["flip"], result.Disagreements);
    }

    [Fact]
    public async Task TheCostLimit_StopsTheCalibrationAndSaysSo()
    {
        var judge = new ByAnswer((_, _) => new EvalVerdict(true, "r", 0.5m));

        var result = await EvalJudgeCalibrator.CalibrateAsync(judge, [Ex("a", true), Ex("b", true), Ex("c", true)], "v1", TestContext.Current.CancellationToken, maxCostUsd: 0.7m);

        Assert.Equal(2, result.Judged);
        Assert.Equal(1, result.Unjudged);
        Assert.Contains("cost", result.BudgetExceeded, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(6, null)]
    [InlineData(1, 0)]
    public async Task ImpossibleSettings_AreRefused(int repeats, int? cap)
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => EvalJudgeCalibrator.CalibrateAsync(
            new NoJudge(), [Ex("a", true)], "v1", TestContext.Current.CancellationToken, repeats, cap));

    private sealed class NoJudge : IEvalJudge
    {
        public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken) => Task.FromResult<EvalVerdict?>(null);
    }
}

public sealed class EvalAuditEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheEntry_HoldsWhoWhatAndCost_ButNoInputNoAnswerNoNoteAndNoErrorText()
    {
        var report = new EvalReport(2,
        [
            new("B", 1, [new EvalCheck("c", false, "secret note ana@example.com")], 0.2m, null, ["answer with ana@example.com"]),
            new("A", 1, [new EvalCheck("c", true, "")], 0.1m, null, ["fine"]),
            new("A", 2, [], 0.1m, "HttpRequestException: token abc123 refused", []),
        ], [], "cost budget of 1 USD reached");
        var run = new EvalRunRecord("r1", "t", "user-1", "BudgetExceeded", 2, ["A", "B"], Now, Now.AddMinutes(1),
            "InvalidOperationException: ana@example.com leaked", "v1", report, "r0", new Dictionary<string, string> { ["model"] = "m" });

        var entry = EvalAuditEntry.From(run);

        Assert.Equal(("r1", "t", "user-1"), (entry.RunId, entry.TenantId, entry.StartedBy));
        Assert.Equal(["A", "B"], entry.CasesRun);
        Assert.Equal(3, entry.Results);
        Assert.Equal(2, entry.FailedResults);
        Assert.Equal(0.4m, entry.TotalCost);
        Assert.Equal("InvalidOperationException", entry.ErrorType);
        Assert.Equal("r0", entry.ResumedFromRunId);
        var text = System.Text.Json.JsonSerializer.Serialize(entry);
        Assert.DoesNotContain("ana@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("answer", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunWithNoReport_HasAnEmptyButValidEntry()
    {
        var entry = EvalAuditEntry.From(new EvalRunRecord("r1", "t", "u", "Running", 1, [], Now, null, null, null, null));

        Assert.Empty(entry.CasesRun);
        Assert.Equal(0, entry.Results);
        Assert.Null(entry.ErrorType);
        Assert.Empty(entry.Metadata);
    }

    [Theory]
    [InlineData("not a type: x", "Error")]
    [InlineData("TaskCanceledException", "TaskCanceledException")]
    public void AnErrorWhoseHeadIsNotATypeName_IsReducedToAGenericWord(string error, string expected)
        => Assert.Equal(expected, EvalAuditEntry.From(new EvalRunRecord("r", "t", "u", "Failed", 1, [], Now, Now, error, null, null)).ErrorType);
}
