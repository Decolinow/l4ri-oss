using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.X.Tests.Live;

/// <summary>
/// Offline tests of the X live suite itself. They always run (no token, no network, no process environment): the dry run
/// executes every scenario against the fake X API, and the guards (gate, steps, action budget, public-post confirmation, host
/// refusal through the dependency injection container, redaction, cleanup) are checked directly.
/// </summary>
public sealed class XLiveHarnessTests
{
    private const string TestToken = "test-token-0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_X", "1"), ("LARI_TEST_LIVE_X_API_KEY", TestToken), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeAndDeletesEveryPost()
    {
        var run = XLiveRun.Create(Env(("LARI_TEST_LIVE_X_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, s => run.Scenarios.PostReadDeleteAsync(s, XSteps.PostReadDelete));
        await run.Suite.RunAsync("dry 2", 0m, s => run.Scenarios.SameKeyTwiceAsync(s, XSteps.SameKeyTwice));
        await run.Suite.RunAsync("dry 3", 0m, s => run.Scenarios.DifferentKeysSameTextAsync(s, XSteps.DifferentKeysSameText));
        await run.Suite.RunAsync("dry 4", 0m, s => run.Scenarios.RejectsABadTokenAsync(s, XSteps.BadToken));

        Assert.Equal(0, run.Fake!.LivePosts);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.All(run.Fake.Handler.Requests.Where(r => r.Method == HttpMethod.Post), r => Assert.NotNull(r.Header("X-Lari-Idempotency-Key")));
        Assert.Contains(run.Report.Lines, l => l.Contains("same_key_second_publish") && l.Contains("rejected"));
        Assert.Contains(run.Report.Lines, l => l.Contains("rate_limit_headers") && l.Contains("x-rate-limit-remaining=99"));
    }

    [Fact]
    public async Task WithoutTheConfirmationNothingIsBuiltOrSent()
    {
        var run = XLiveRun.Create(Env(Enabled()));

        Assert.False(LivePublicPost.Allowed(run.Suite));
        Assert.Equal("LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST", LivePublicPost.Variable(run.Suite));
        Assert.False(LivePublicPost.Allowed(XLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST", "yes")))).Suite));
        Assert.True(LivePublicPost.Allowed(XLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST", "1")))).Suite));
        var s = new LiveScenario(run.Suite, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Scenarios.PostReadDeleteAsync(s, XSteps.PostReadDelete));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Scenarios.SameKeyTwiceAsync(s, XSteps.SameKeyTwice));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Scenarios.DifferentKeysSameTextAsync(s, XSteps.DifferentKeysSameText));

        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0, run.Budget.Requests);
    }

    [Fact]
    public void WithoutTheSwitchOrTheTokenEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = XLiveRun.Create(Env()).Suite;
        var noKey = XLiveRun.Create(Env(("LARI_TEST_LIVE_X", "1"))).Suite;

        Assert.Contains("LARI_TEST_LIVE_X=1", off.Gate("bad-token", 0m).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_X_API_KEY", noKey.Gate("bad-token", 0m).SkipReason);
        Assert.DoesNotContain(TestToken, noKey.Gate("bad-token", 0m).SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = XLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_X_STEPS", "readonly")))).Suite;
        var one = XLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_X_STEPS", "same-key-twice")))).Suite;

        Assert.True(readOnly.Gate("bad-token", 0m).CanRun);
        Assert.False(readOnly.Gate("post-read-delete", 0m).CanRun);
        Assert.True(one.Gate("same-key-twice", 0m).CanRun);
        Assert.False(one.Gate("bad-token", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => XLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_X_STEPS", "post-delete")))));
    }

    [Fact]
    public void TheActionBudgetStopsBeforeAScenarioThatWouldPassTheCap()
    {
        var run = XLiveRun.Create(Env(("LARI_TEST_LIVE_X_DRYRUN", "1"), ("LARI_TEST_LIVE_X_MAX_ACTIONS", "3")));

        run.Budget.Reserve("first", 3);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 1));

        Assert.Contains("LARI_TEST_LIVE_X_MAX_ACTIONS", stop.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.Equal(10, XLiveRun.Create(Env()).Budget.Max);
    }

    [Fact]
    public async Task ARealHostRequestedThroughTheContainerIsRefusedAndTheFakeSeesNothing()
    {
        var run = XLiveRun.Create(Env(("LARI_TEST_LIVE_X_DRYRUN", "1"), ("LARI_TEST_LIVE_X_BASE_URL", "https://api.x.com")));
        using var clients = run.Build(null);
        using var http = clients.Provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://api.x.com/2/tweets/1", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.Equal(XLiveRun.DryBaseUrl, run.Suite.BaseUrl("https://api.x.com", XLiveRun.DryBaseUrl));
    }

    [Fact]
    public void ANonHttpsBaseUrlIsRefusedLive()
    {
        var live = XLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_X_BASE_URL", "http://example.invalid"))));

        Assert.Throws<InvalidOperationException>(() => live.Build(null));
    }
}
