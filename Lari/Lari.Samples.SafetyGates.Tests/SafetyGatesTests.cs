using Lari.Samples.Common;

namespace Lari.Samples.SafetyGates.Tests;

public sealed class SafetyGatesTests
{
    [Fact(Timeout = 120000)]
    public async Task Guardrails_redact_withhold_and_stop_a_run_before_the_model()
    {
        var report = await GuardrailsScenario.RunAsync(Silent(), TestContext.Current.CancellationToken);

        var verdicts = report.Cases.ToDictionary(c => c.Name, c => c.Verdict);
        Assert.Equal("Pass", verdicts["clean question"]);
        Assert.Equal("Redact", verdicts["personal data"]);
        Assert.Equal("Review", verdicts["prompt injection"]);
        Assert.Equal("Block", verdicts["denied phrase"]);
        Assert.Equal("Redact", verdicts["secret in a tool call"]);
        Assert.Equal("Block", verdicts["outside content"]);
        Assert.Equal("Block", verdicts["decision model"]);
        Assert.DoesNotContain("4111 1111", report.Cases.Single(c => c.Name == "personal data").Content, StringComparison.Ordinal);
        Assert.Contains("guardrail", report.BlockedRunMessage, StringComparison.Ordinal);
        Assert.Equal(0, report.ModelCallsOfBlockedRun);
    }

    [Fact(Timeout = 120000)]
    public async Task The_eval_gate_passes_the_current_prompt_and_catches_the_worse_one()
    {
        var report = await EvalsScenario.RunAsync(Silent(), TestContext.Current.CancellationToken);

        Assert.True(report.BaselineClean);
        Assert.False(report.CandidateClean);
        Assert.Equal(["returns: names-the-window"], report.CandidateFailures);
    }

    [Fact(Timeout = 120000)]
    public async Task A_token_never_does_more_than_its_permissions()
    {
        var report = await CeilingScenario.RunAsync(Silent(), TestContext.Current.CancellationToken);

        Assert.Equal(["publish_report", "read_report"], report.SessionRan);
        Assert.Equal(["read_report"], report.TokenRan);
        Assert.Equal(1, report.TokenDenials);
        Assert.Contains("does not hold", report.WiderTokenRefusal, StringComparison.Ordinal);
        Assert.False(report.RevokedTokenAuthenticates);
    }

    [Fact(Timeout = 120000)]
    public async Task Two_runs_print_the_same_lines()
    {
        var first = new StringWriter();
        var second = new StringWriter();

        Assert.Equal(0, await SafetyGatesApp.RunAsync([], first, SampleMode.Offline, TestContext.Current.CancellationToken));
        Assert.Equal(0, await SafetyGatesApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken));

        Assert.Equal(first.ToString(), second.ToString());
    }

    private static SampleConsole Silent() => new([], new StringWriter());
}
