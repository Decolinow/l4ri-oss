using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests.Live;

/// <summary>
/// Offline tests of the live suite itself. They always run (no key, no network, no process environment): the dry run
/// executes every scenario against the fake upstream, and the guards of the shared <see cref="LiveSuite"/> (gate, cost
/// cap, steps, redaction, https-only, no path to a real host) are checked directly.
/// </summary>
public sealed class OpenRouterLiveHarnessTests
{
    private const string TestKey = "test-key-0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static OpenRouterLiveRun DryRun(params (string, string)[] extra)
        => OpenRouterLiveRun.Create(Env([("LARI_TEST_LIVE_OPENROUTER_DRYRUN", "1"), .. extra]));

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeUpstreamWithTheDefaultCap()
    {
        var run = DryRun();
        var target = run.Target();

        await ChatLiveScenarios.ListsModels(target);
        await ChatLiveScenarios.AnswersAShortPrompt(target);
        await ChatLiveScenarios.StreamsAShortAnswer(target);
        await ChatLiveScenarios.CallsATool(target);
        await ChatLiveScenarios.EmbedsOneString(target);
        await ChatLiveScenarios.RejectsABadKey(target);

        Assert.Equal(0.05m, run.Suite.MaxCostUsd);
        Assert.True(run.Suite.Spent > 0 && run.Suite.Spent <= run.Suite.MaxCostUsd, "The default cap must fit a whole default run.");
        Assert.NotEmpty(run.Fake!.Requests);
        Assert.All(run.Fake.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Requests.Count, run.Suite.RequestCount);
    }

    [Fact]
    public async Task ATinyCapSendsNoRequestAtAll()
    {
        var run = DryRun(("LARI_TEST_LIVE_OPENROUTER_MAX_COST_USD", "0.000001"));
        var target = run.Target();

        Assert.False(run.Suite.Gate("completion", 0.005m, "MODEL").CanRun);
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("2 AnswersAShortPrompt", 0.005m, _ => target.CreateChat(null)
            .GetResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")])));

        Assert.Empty(run.Fake!.Requests);
        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0m, run.Suite.Spent);
    }

    [Fact]
    public void TheRunLevelGuardStopsWhenTheSumOfEstimatesWouldPassTheCap()
    {
        var run = DryRun(("LARI_TEST_LIVE_OPENROUTER_MAX_COST_USD", "0.01"));

        run.Suite.Reserve("first", 0.006m);
        var stop = Assert.Throws<LiveStopException>(() => run.Suite.Reserve("second", 0.006m));

        Assert.Contains("LARI_TEST_LIVE_OPENROUTER_MAX_COST_USD", stop.Message);
        Assert.Equal(0.006m, run.Suite.Spent);
    }

    [Fact]
    public void WithoutTheSwitchOrTheKeyOrTheModelEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = OpenRouterLiveRun.Create(Env()).Suite;
        var noKey = OpenRouterLiveRun.Create(Env(("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_MODEL", "some/model"))).Suite;
        var noModel = OpenRouterLiveRun.Create(Env(("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_API_KEY", TestKey))).Suite;
        var noEmbed = OpenRouterLiveRun.Create(Env(
            ("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_API_KEY", TestKey), ("LARI_TEST_LIVE_OPENROUTER_MODEL", "some/model"))).Suite;

        Assert.Contains("LARI_TEST_LIVE_OPENROUTER=1", off.Gate("completion", 0.005m, "MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENROUTER_API_KEY", noKey.Gate("completion", 0.005m, "MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENROUTER_MODEL", noModel.Gate("completion", 0.005m, "MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENROUTER_EMBED_MODEL", noEmbed.Gate("embeddings", 0.002m, "MODEL", "EMBED_MODEL").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_OPENROUTER_TOOLS", noEmbed.Gate("tools", 0.005m, "MODEL", "TOOLS").SkipReason);
        Assert.True(noEmbed.Gate("completion", 0.005m, "MODEL").CanRun);
        Assert.DoesNotContain(TestKey, noModel.Gate("completion", 0.005m, "MODEL").SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = OpenRouterLiveRun.Create(Env(
            ("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_API_KEY", TestKey), ("LARI_TEST_LIVE_OPENROUTER_MODEL", "m"),
            ("LARI_TEST_LIVE_OPENROUTER_STEPS", "readonly"))).Suite;

        Assert.True(readOnly.Gate("models", 0m, "MODEL").CanRun);
        Assert.True(readOnly.Gate("errors", 0m, "MODEL").CanRun);
        Assert.False(readOnly.Gate("completion", 0.005m, "MODEL").CanRun);
        Assert.Throws<InvalidOperationException>(() => OpenRouterLiveRun.Create(Env(
            ("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_STEPS", "complettion"))));
    }

    [Fact]
    public void ANonHttpsBaseUrlIsRefusedAndStrayVariablesDoNotBreakAnUnenabledRun()
    {
        var live = OpenRouterLiveRun.Create(Env(
            ("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_API_KEY", TestKey), ("LARI_TEST_LIVE_OPENROUTER_MODEL", "m"),
            ("LARI_TEST_LIVE_OPENROUTER_BASE_URL", "http://example.invalid/api/v1")));

        Assert.Throws<InvalidOperationException>(() => live.Target().CreateChat(null));
        var off = OpenRouterLiveRun.Create(Env(("LARI_TEST_LIVE_OPENROUTER_BASE_URL", "http://x"), ("LARI_TEST_LIVE_OPENROUTER_STEPS", "nonsense")));
        Assert.False(off.Suite.Gate("completion", 0.005m, "MODEL").CanRun);
    }

    [Fact]
    public async Task TheDryRunHasNoPathToARealHostAndNeverUsesTheRealKey()
    {
        var run = DryRun(("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_API_KEY", "real-looking-key-0123456789"),
            ("LARI_TEST_LIVE_OPENROUTER_BASE_URL", "https://openrouter.ai/api/v1"));

        Assert.True(run.Suite.DryRun);
        Assert.Equal(LiveSuite.FakeKey, run.Suite.ApiKey);
        using var http = new HttpClient(run.Suite.CreateHandler(() => run.Fake!));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://openrouter.ai/api/v1/models", TestContext.Current.CancellationToken));
        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Requests);
        Assert.Equal("https://openrouter.invalid/api/v1", run.Suite.BaseUrl("https://openrouter.ai/api/v1", OpenRouterLiveRun.DryBaseUrl));
    }

    [Fact]
    public async Task SecretsAreRedactedFromEveryFailureTheSuiteThrowsAndPrints()
    {
        var suite = OpenRouterLiveRun.Create(Env(
            ("LARI_TEST_LIVE_OPENROUTER", "1"), ("LARI_TEST_LIVE_OPENROUTER_API_KEY", TestKey))).Suite;
        var printed = new List<string>();
        suite.Sink = printed.Add;

        var error = await Assert.ThrowsAsync<LiveScenarioException>(() => suite.RunAsync("redaction", 0m, _ =>
            throw new InvalidOperationException($"upstream said Bearer abcdefghijklmnop and {TestKey} and {"sk" + "-lookalike-0123456789abcdef"} and {"ASIA" + "ABCDEFGHIJKLMNOP"}")));

        Assert.DoesNotContain(TestKey, error.Message);
        Assert.DoesNotContain("abcdefghijklmnop", error.Message);
        Assert.DoesNotContain("-lookalike-0123", error.Message);
        Assert.DoesNotContain("ASIA" + "ABCDEFG", error.Message);
        Assert.Contains(LiveSuite.Mask, error.Message);
        Assert.All(printed, line => Assert.DoesNotContain(TestKey, line));
        Assert.Equal($"a {LiveSuite.Mask} b", suite.Redact("a 123456789012 b"));
        Assert.Equal($"a {LiveSuite.Mask} b", suite.Redact($"a {LiveSuite.FakeKey} b"));
    }
}
