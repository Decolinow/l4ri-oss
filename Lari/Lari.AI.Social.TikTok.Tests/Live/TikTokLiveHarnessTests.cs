using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Live;

/// <summary>
/// Offline tests of the TikTok live suite itself. They always run (no token, no network, no process environment): the dry run
/// executes every scenario against the fake TikTok API, and the guards (gate, steps, action budget, direct-post confirmation,
/// private-only privacy levels, host refusal through the dependency injection container, redaction) are checked directly.
/// </summary>
public sealed class TikTokLiveHarnessTests
{
    private const string TestToken = "test-token-0123456789abcdef";
    private const string TestOpenId = "open-id-abcdef0123";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_TIKTOK", "1"), ("LARI_TEST_LIVE_TIKTOK_API_KEY", TestToken), ("LARI_TEST_LIVE_TIKTOK_OPEN_ID", TestOpenId), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeAndNeverPostsPublicly()
    {
        var run = TikTokLiveRun.Create(Env(("LARI_TEST_LIVE_TIKTOK_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.ReadsCreatorInfoAsync);
        await run.Suite.RunAsync("dry 2", 0m, run.UploadsToTheInboxAsync);
        await run.Suite.RunAsync("dry 3", 0m, run.SameKeyTwiceAsync);
        await run.Suite.RunAsync("dry 4", 0m, run.PostsPrivatelyAsync);
        await run.Suite.RunAsync("dry 5", 0m, run.RejectsABadTokenAsync);

        Assert.Empty(run.Fake!.PublicAttempts);
        Assert.Equal(4, run.Fake.Inits);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.Contains(run.Report.Lines, l => l.Contains("privacy_level_used") && l.Contains("SELF_ONLY"));
        Assert.Contains(run.Report.Lines, l => l.Contains("same_key_second_init") && l.Contains("ignored"));
        Assert.Contains(run.Report.Lines, l => l.Contains("leftover") && l.Contains("TikTok app"));
        Assert.Contains(run.Fake.Handler.Requests, r => r.Header("Idempotency-Key") is not null);
    }

    [Fact]
    public async Task ADirectPostWithoutTheConfirmationThrowsBeforeAnyClientIsBuilt()
    {
        var run = TikTokLiveRun.Create(Env(Enabled()));

        Assert.False(TikTokLiveRun.DirectAllowed(run.Suite));
        Assert.False(TikTokLiveRun.DirectAllowed(TikTokLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT", "yes")))).Suite));
        Assert.True(TikTokLiveRun.DirectAllowed(TikTokLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT", "1")))).Suite));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.PostsPrivatelyAsync(new LiveScenario(run.Suite, CancellationToken.None)));

        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0, run.Budget.Requests);
    }

    [Fact]
    public void OnlyPrivatePrivacyLevelsAreEverChosenForADirectPost()
    {
        Assert.DoesNotContain("PUBLIC_TO_EVERYONE", TikTokLiveRun.AcceptablePrivacyLevels);
        Assert.Equal("SELF_ONLY", TikTokLiveRun.AcceptablePrivacyLevels[0]);
        Assert.Null(TikTokLiveRun.AcceptablePrivacyLevels.FirstOrDefault(new[] { "PUBLIC_TO_EVERYONE" }.Contains));
    }

    [Fact]
    public void WithoutTheSwitchTheTokenOrTheOpenIdEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = TikTokLiveRun.Create(Env()).Suite;
        var noKey = TikTokLiveRun.Create(Env(("LARI_TEST_LIVE_TIKTOK", "1"))).Suite;
        var noId = TikTokLiveRun.Create(Env(("LARI_TEST_LIVE_TIKTOK", "1"), ("LARI_TEST_LIVE_TIKTOK_API_KEY", TestToken))).Suite;
        var noVideo = TikTokLiveRun.Create(Env(Enabled())).Suite;

        Assert.Contains("LARI_TEST_LIVE_TIKTOK=1", off.Gate("creator-info", 0m, "OPEN_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_TIKTOK_API_KEY", noKey.Gate("creator-info", 0m, "OPEN_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_TIKTOK_OPEN_ID", noId.Gate("creator-info", 0m, "OPEN_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_TIKTOK_VIDEO_FILE", noVideo.Gate("inbox-upload", 0m, "OPEN_ID", "VIDEO_FILE").SkipReason);
        Assert.DoesNotContain(TestToken, noId.Gate("creator-info", 0m, "OPEN_ID").SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = TikTokLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_TIKTOK_STEPS", "readonly")))).Suite;

        Assert.True(readOnly.Gate("creator-info", 0m).CanRun);
        Assert.True(readOnly.Gate("bad-token", 0m).CanRun);
        Assert.False(readOnly.Gate("inbox-upload", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => TikTokLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_TIKTOK_STEPS", "inbox")))));
    }

    [Fact]
    public void TheActionBudgetStopsBeforeAScenarioThatWouldPassTheCap()
    {
        var run = TikTokLiveRun.Create(Env(("LARI_TEST_LIVE_TIKTOK_DRYRUN", "1"), ("LARI_TEST_LIVE_TIKTOK_MAX_ACTIONS", "3")));

        run.Budget.Reserve("first", 3);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 1));

        Assert.Contains("LARI_TEST_LIVE_TIKTOK_MAX_ACTIONS", stop.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
    }

    [Fact]
    public async Task ARealHostRequestedThroughTheContainerIsRefusedAndTheOpenIdIsRedacted()
    {
        var run = TikTokLiveRun.Create(Env(("LARI_TEST_LIVE_TIKTOK_DRYRUN", "1"), ("LARI_TEST_LIVE_TIKTOK_OPEN_ID", TestOpenId)));
        using var clients = run.Build();
        using var http = clients.Provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://open.tiktokapis.com/v2/post/publish/status/fetch/", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.DoesNotContain(TestOpenId, run.Suite.Redact($"open id {TestOpenId}"));
    }
}
