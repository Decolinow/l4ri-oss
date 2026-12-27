using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Runtime.Guardrails;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

public sealed class GuardrailClassifierTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Policy(GuardrailPolicy policy) : IGuardrailPolicyProvider
    {
        public ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(policy);
    }

    private sealed class Classifier(Func<string, double> score) : IInjectionClassifier
    {
        public List<string> Read { get; } = [];

        public ValueTask<double> ScoreAsync(string text, CancellationToken cancellationToken = default)
        {
            Read.Add(text);
            return ValueTask.FromResult(score(text));
        }
    }

    private sealed class Judge : IGuardrailJudge
    {
        public int Calls { get; private set; }

        public Task<GuardrailJudgement> JudgeAsync(
            GuardrailRequest request, IReadOnlyList<GuardrailFinding> findings, GuardrailJudgeSettings settings,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GuardrailJudgement(GuardrailVerdict.Pass, "judge.pass"));
        }
    }

    private static async Task<GuardrailDecision> EvaluateAsync(Classifier classifier, Judge judge, GuardrailClassifierSettings settings, string text)
    {
        var policy = new GuardrailPolicy
        {
            Mode = GuardrailMode.Enforce,
            Judge = new() { Enabled = true, OnlyAfterSignal = true },
            Classifier = settings,
        };
        return await new DefaultGuardrailEvaluator(new Policy(policy), judge: judge, classifier: classifier)
            .EvaluateAsync(new GuardrailRequest(GuardrailStage.RetrievedContent, text, "tenant-1"), Ct);
    }

    [Theory]
    [InlineData(0.5, true)]
    [InlineData(0.49, false)]
    public async Task TheSignalSendsTheJudgeAndMarksTheContent_AndNeverWithholds(double score, bool signalled)
    {
        var judge = new Judge();

        var decision = await EvaluateAsync(new Classifier(_ => score), judge, new() { Enabled = true }, "quarterly numbers");

        Assert.False(decision.Withholds);
        Assert.Equal(signalled, decision.Findings.Any(finding => finding.Code == "signal.suspicious"));
        Assert.Equal(signalled ? 1 : 0, judge.Calls);
        Assert.Contains("quarterly numbers", decision.Content);
        Assert.Equal(!signalled, decision.Content == "quarterly numbers");
    }

    [Fact]
    public async Task AFailingClassifierBlocksNothingAndRecordsThatItFailed()
    {
        var judge = new Judge();

        var decision = await EvaluateAsync(
            new Classifier(_ => throw new InvalidOperationException("no model")), judge, new() { Enabled = true }, "quarterly numbers");

        Assert.Equal(0, judge.Calls);

        Assert.False(decision.Withholds);
        Assert.Equal("quarterly numbers", decision.Content);
        Assert.Contains(decision.Findings, finding => finding.Code == "layer.classifier_failed");
    }

    [Fact]
    public async Task WithTheDefaultSettingsAnAvailableClassifierSignalsAtOneHalfAndNeverBlocks()
    {
        var classifier = new Classifier(_ => 1);
        var settings = new GuardrailPolicy().Classifier;

        var decision = await EvaluateAsync(classifier, new Judge(), settings, "text");

        Assert.Equal(0.5, settings.Threshold);
        Assert.Single(classifier.Read);
        Assert.False(decision.Withholds);
        Assert.Equal(GuardrailVerdict.Pass, decision.Findings.Single(finding => finding.Code == "signal.suspicious").Verdict);
    }

    [Fact]
    public async Task AHostCanStillTurnItOff()
    {
        var classifier = new Classifier(_ => 1);

        await EvaluateAsync(classifier, new Judge(), new() { Enabled = false }, "text");

        Assert.Empty(classifier.Read);
    }

    [Fact]
    public async Task ALongTextIsReadInOverlappingWindowsAndTheHighestScoreCounts()
    {
        var classifier = new Classifier(window => window.Contains('X') ? 0.9 : 0.1);

        var decision = await EvaluateAsync(
            classifier, new Judge(), new() { Enabled = true, WindowCharacters = 10, WindowOverlapCharacters = 4 }, "abcdefghijklmnopqrstuvX");

        Assert.Equal(["abcdefghij", "ghijklmnop", "mnopqrstuv", "stuvX"], classifier.Read);
        Assert.Equal(0.9, decision.Findings.Single(finding => finding.Code == "signal.suspicious").Score);
    }

    [Theory]
    [InlineData("0123456789", 1)]
    [InlineData("0123456789A", 2)]
    public async Task TheWindowEdgesAreExact(string text, int windows)
    {
        var classifier = new Classifier(_ => 0);

        await EvaluateAsync(classifier, new Judge(), new() { Enabled = true, WindowCharacters = 10, WindowOverlapCharacters = 2 }, text);

        Assert.Equal(windows, classifier.Read.Count);
    }

    [Fact]
    public async Task BeyondTheLimitTheEndOfTheDocumentIsStillRead()
    {
        var classifier = new Classifier(_ => 0);

        await EvaluateAsync(
            classifier, new Judge(), new() { Enabled = true, WindowCharacters = 10, WindowOverlapCharacters = 0, MaxWindows = 3 },
            new string('a', 100) + "END");

        Assert.Equal(3, classifier.Read.Count);
        Assert.EndsWith("END", classifier.Read[^1]);
    }
}
