using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Live;

/// <summary>
/// Offline tests of the YouTube live suite itself. They always run (no token, no network, no process environment): the dry run
/// executes every scenario against the fake YouTube API, and the guards (gate, steps, action budget, single upload per run,
/// private-only uploads, host refusal through the dependency injection container, redaction) are checked directly.
/// </summary>
public sealed class YouTubeLiveHarnessTests
{
    private const string TestToken = "test-token-0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_YOUTUBE", "1"), ("LARI_TEST_LIVE_YOUTUBE_API_KEY", TestToken), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioUploadsOnlyPrivateAndDeletesTheVideo()
    {
        var run = YouTubeLiveRun.Create(Env(("LARI_TEST_LIVE_YOUTUBE_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.UploadsAPrivateVideoReadsItAndDeletesItAsync);
        await run.Suite.RunAsync("dry 2", 0m, run.RejectsABadTokenAsync);

        Assert.Empty(run.Fake!.PublicAttempts);
        Assert.Equal(1, run.Fake.Created);
        Assert.Equal(0, run.Fake.LiveVideos);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.Contains(run.Report.Lines, l => l.Contains("estimated_quota_units") && l.Contains("52 general units") && l.Contains("plus 1 upload"));
        Assert.Contains(run.Report.Lines, l => l.Contains("delete") && l.Contains("Deleted"));
        Assert.Contains(run.Report.Lines, l => l.Contains("permalink") && l.Contains("True"));
    }

    [Fact]
    public async Task AtMostOneUploadIsMadePerRun()
    {
        var run = YouTubeLiveRun.Create(Env(("LARI_TEST_LIVE_YOUTUBE_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.UploadsAPrivateVideoReadsItAndDeletesItAsync);
        await Assert.ThrowsAsync<LiveScenarioException>(() => run.Suite.RunAsync("dry 2", 0m, run.UploadsAPrivateVideoReadsItAndDeletesItAsync));

        Assert.Equal(1, run.Fake!.Created);
    }

    [Fact]
    public void WithoutTheSwitchTheTokenOrTheVideoEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = YouTubeLiveRun.Create(Env()).Suite;
        var noKey = YouTubeLiveRun.Create(Env(("LARI_TEST_LIVE_YOUTUBE", "1"))).Suite;
        var noVideo = YouTubeLiveRun.Create(Env(Enabled())).Suite;

        Assert.Contains("LARI_TEST_LIVE_YOUTUBE=1", off.Gate("bad-token", 0m).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_YOUTUBE_API_KEY", noKey.Gate("bad-token", 0m).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_YOUTUBE_VIDEO_FILE", noVideo.Gate("private-upload-status-delete", 0m, "VIDEO_FILE").SkipReason);
        Assert.DoesNotContain(TestToken, noKey.Gate("bad-token", 0m).SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = YouTubeLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_YOUTUBE_STEPS", "readonly")))).Suite;

        Assert.True(readOnly.Gate("bad-token", 0m).CanRun);
        Assert.False(readOnly.Gate("private-upload-status-delete", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => YouTubeLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_YOUTUBE_STEPS", "upload")))));
    }

    [Fact]
    public void TheActionBudgetStopsBeforeAScenarioThatWouldPassTheCap()
    {
        var run = YouTubeLiveRun.Create(Env(("LARI_TEST_LIVE_YOUTUBE_DRYRUN", "1"), ("LARI_TEST_LIVE_YOUTUBE_MAX_ACTIONS", "3")));

        run.Budget.Reserve("upload", 3);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 1));

        Assert.Contains("LARI_TEST_LIVE_YOUTUBE_MAX_ACTIONS", stop.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.Equal(4, YouTubeLiveRun.Create(Env()).Budget.Max);
    }

    [Fact]
    public async Task ARealHostRequestedThroughTheContainerIsRefusedAndTheFakeSeesNothing()
    {
        var run = YouTubeLiveRun.Create(Env(("LARI_TEST_LIVE_YOUTUBE_DRYRUN", "1")));
        using var clients = run.Build();
        using var http = clients.Provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://www.googleapis.com/youtube/v3/videos?part=status&id=x", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
    }
}
