using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests.Live;

/// <summary>
/// Offline tests of the live suite itself. They always run (no key, no network): the dry run executes every scenario
/// against the fake upstream, and the guards (gate, cost cap, steps, redaction, https-only) are checked directly.
/// </summary>
public sealed class AnthropicLiveHarnessTests
{
    private const string TestKey = "sk-ant-test-0123456789";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [(LiveVariables.Enable, "1"), (LiveVariables.ApiKey, TestKey), (LiveVariables.Model, "claude-haiku-5-5"), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeUpstream()
    {
        var run = LiveRun.CreateDryRun();

        foreach (var (step, scenario) in new (string, Func<LiveRun, Task>)[]
        {
            (LiveSteps.Models, AnthropicLiveScenarios.ListsModels),
            (LiveSteps.Completion, AnthropicLiveScenarios.AnswersAShortPrompt),
            (LiveSteps.Streaming, AnthropicLiveScenarios.StreamsAShortAnswer),
            (LiveSteps.Tools, AnthropicLiveScenarios.CallsATool),
            (LiveSteps.ModelB, AnthropicLiveScenarios.ForcedToolChoiceFollowsTheModel),
            (LiveSteps.Cache, AnthropicLiveScenarios.ReportsCacheUsage),
            (LiveSteps.Cache1h, AnthropicLiveScenarios.ReportsOneHourCacheUsage),
            (LiveSteps.Thinking, AnthropicLiveScenarios.StreamsAndReplaysThinking),
            (LiveSteps.Errors, AnthropicLiveScenarios.RejectsAnUnknownModel),
            (LiveSteps.Errors, AnthropicLiveScenarios.RejectsABadKey)
        })
        {
            Assert.True(run.Gate(step, 0.03m).CanRun, $"Step {step} is not runnable in the dry run.");
            await scenario(run);
        }

        Assert.True(run.Cost.Spent > 0, "The dry run accounted no cost.");
        Assert.True(run.Cost.Spent < run.Cost.Cap);
        Assert.NotEmpty(run.Upstream!.Handler.Requests);
        Assert.All(run.Upstream.Handler.Requests, r => Assert.Equal("api.anthropic.com", r.Uri!.Host));
    }

    [Fact]
    public async Task ADryRunWithATinyCapStopsBeforeTheCallInsteadOfOverspending()
    {
        var run = LiveRun.CreateDryRun(capUsd: 0.000001m);
        run.SkipOnStop = false;

        await Assert.ThrowsAsync<LiveStopException>(() => AnthropicLiveScenarios.AnswersAShortPrompt(run));

        Assert.Empty(run.Upstream!.Handler.Requests);
        Assert.Equal(0m, run.Cost.Spent);
    }

    [Fact]
    public async Task TheCostGuardChargesTheRealUsageAndRefusesWhatCouldPassTheCap()
    {
        var guard = new LiveCostGuard(0.01m);
        var usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 2000, CachedInputTokenCount = 0 };

        var cost = await guard.RecordAsync("claude-haiku-5-5", usage, 0m);

        Assert.Equal((1000m / 1_000_000m * 0.10m) + (2000m / 1_000_000m * 0.50m), cost);
        Assert.Equal(cost, guard.Spent);
        guard.Authorize("a small call", 0.001m);
        Assert.Throws<LiveStopException>(() => guard.Authorize("a large call", 0.0095m));
        // An unpriced model is charged at the most expensive seeded model, never at zero.
        var unpriced = await guard.WorstCaseAsync("claude-brand-new", 1000, 1000);
        var haiku = await guard.WorstCaseAsync("claude-haiku-5-5", 1000, 1000);
        Assert.True(unpriced > haiku);
    }

    [Fact]
    public void WithoutTheSwitchOrTheKeyOrTheModelEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = LiveRun.Create(Env());
        var noKey = LiveRun.Create(Env((LiveVariables.Enable, "1"), (LiveVariables.Model, "claude-haiku-5-5")));
        var noModel = LiveRun.Create(Env((LiveVariables.Enable, "1"), (LiveVariables.ApiKey, TestKey)));

        Assert.Contains(LiveVariables.Enable, off.Gate(LiveSteps.Completion, 0.01m).SkipReason);
        Assert.Contains(LiveVariables.ApiKey, noKey.Gate(LiveSteps.Completion, 0.01m).SkipReason);
        Assert.Contains(LiveVariables.Model, noModel.Gate(LiveSteps.Completion, 0.01m).SkipReason);
        Assert.DoesNotContain("sk-ant-test", noModel.Gate(LiveSteps.Completion, 0.01m).SkipReason);
    }

    [Fact]
    public void TheDefaultCapIsAQuarterDollarAndAnExtraIsSkippedWhenTheCapIsTooLow()
    {
        var defaults = LiveRun.Create(Env(Enabled()));
        var low = LiveRun.Create(Env(Enabled((LiveVariables.MaxCost, "0.02"))));

        Assert.Equal(0.25m, defaults.Cost.Cap);
        Assert.True(defaults.Gate(LiveSteps.Completion, 0.01m).CanRun);
        Assert.True(low.Gate(LiveSteps.Completion, 0.01m).CanRun);
        Assert.False(low.Gate(LiveSteps.Cache, 0.03m).CanRun);
    }

    [Fact]
    public void ExtraStepsAreOptInAndATypoFailsLoudly()
    {
        var plain = LiveRun.Create(Env(Enabled()));
        var cache = LiveRun.Create(Env(Enabled((LiveVariables.Steps, "cache, thinking"))));
        var all = LiveRun.Create(Env(Enabled((LiveVariables.Steps, "all"), (LiveVariables.ModelB, "claude-sonnet-5-5"))));
        var readOnly = LiveRun.Create(Env(Enabled((LiveVariables.Steps, "readonly"))));

        Assert.False(plain.Gate(LiveSteps.Cache, 0.03m).CanRun);
        Assert.True(plain.Gate(LiveSteps.Tools, 0.01m).CanRun);
        Assert.True(cache.Gate(LiveSteps.Cache, 0.03m).CanRun);
        Assert.True(cache.Gate(LiveSteps.Thinking, 0.03m).CanRun);
        Assert.False(cache.Gate(LiveSteps.Errors, 0m).CanRun);
        Assert.All(LiveSteps.Extras, step => Assert.True(all.Gate(step, 0.03m).CanRun, step));
        Assert.True(readOnly.Gate(LiveSteps.Models, 0m).CanRun);
        Assert.False(readOnly.Gate(LiveSteps.Completion, 0.01m).CanRun);
        Assert.Throws<InvalidOperationException>(() => LiveRun.Create(Env(Enabled((LiveVariables.Steps, "cahce")))));
    }

    [Fact]
    public void ANonHttpsBaseUrlIsRefusedAndStrayVariablesDoNotBreakAnUnenabledRun()
    {
        Assert.Throws<InvalidOperationException>(() => LiveRun.Create(Env(Enabled((LiveVariables.BaseUrl, "http://localhost:9999")))));
        Assert.Throws<InvalidOperationException>(() => LiveRun.Create(Env(Enabled((LiveVariables.BaseUrl, "ftp://example.com")))));
        var off = LiveRun.Create(Env((LiveVariables.BaseUrl, "http://localhost:9999"), (LiveVariables.Steps, "nonsense")));
        Assert.False(off.Gate(LiveSteps.Completion, 0.01m).CanRun);
    }

    [Fact]
    public void TheDryRunSwitchWinsOverTheLiveSwitchAndNeverUsesTheRealKey()
    {
        var run = LiveRun.Create(Env(
            (LiveVariables.DryRun, "1"), (LiveVariables.Enable, "1"), (LiveVariables.ApiKey, "sk-ant-real-looking-0123456789")));

        Assert.True(run.DryRun);
        Assert.NotNull(run.Upstream);
        Assert.Equal(FakeAnthropicUpstream.ValidKey, run.ApiKey);
    }

    [Fact]
    public async Task KeysAreRedactedFromEveryFailureTheSuiteThrows()
    {
        var run = LiveRun.CreateDryRun();
        const string secret = "sk-ant-api03-SECRETSECRETSECRET";

        var error = await Assert.ThrowsAsync<LiveScenarioException>(() => run.RunAsync("redaction", _ =>
            throw new InvalidOperationException($"upstream said x-api-key: {secret} and also {secret}")));

        Assert.DoesNotContain("SECRETSECRET", error.Message);
        Assert.Contains(LiveRedactor.Mask, error.Message);
        Assert.Equal($"a {LiveRedactor.Mask} b", LiveRedactor.Apply($"a {FakeAnthropicUpstream.ValidKey} b", FakeAnthropicUpstream.ValidKey));
    }

    [Fact]
    public async Task TheFakeUpstreamAnswersAnOrdinaryRequestAndRejectsAWrongKey()
    {
        var run = LiveRun.CreateDryRun();
        using var client = run.CreateClient("claude-haiku-5-5");

        var ok = await client.Client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 1024 }, TestContext.Current.CancellationToken);
        using var bad = run.CreateClient("claude-haiku-5-5", apiKey: "wrong");
        var error = await Assert.ThrowsAsync<LariException>(() => bad.Client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken));

        Assert.Equal("ok", ok.Text);
        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
    }
}
