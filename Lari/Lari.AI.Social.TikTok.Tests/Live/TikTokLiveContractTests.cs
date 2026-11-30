using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a dedicated TikTok test creator account. Without
/// <c>LARI_TEST_LIVE_TIKTOK=1</c>, <c>LARI_TEST_LIVE_TIKTOK_API_KEY</c> (an access token with the Content Posting scopes) and
/// <c>LARI_TEST_LIVE_TIKTOK_OPEN_ID</c> every test is skipped, never failed. Posts go to the creator's inbox as drafts (the
/// default mode; nothing is visible to anyone); the API cannot delete a draft, so the run lists each one as a leftover to delete
/// in the TikTok app. <c>direct-private</c> needs <c>LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT=1</c> and uses only a private privacy
/// level. Other variables: <c>_VIDEO_FILE</c> (a few-second local MP4 that meets TikTok's minimum spec; required by the
/// publishing steps), <c>_STEPS</c> (<c>creator-info</c>, <c>inbox-upload</c>, <c>same-key-twice</c>, <c>direct-private</c>,
/// <c>bad-token</c>, <c>all</c>, <c>readonly</c>), <c>_MAX_ACTIONS</c> (default 10), <c>_MAX_SECONDS</c> (default 60),
/// <c>_REPORT_FILE</c>, <c>_BASE_URL</c> (https only). <c>LARI_TEST_LIVE_TIKTOK_DRYRUN=1</c> runs against a local fake on a
/// <c>.invalid</c> host. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class TikTokLiveContractTests
{
    [Fact]
    public async Task ReadsCreatorInfo()
    {
        var run = TikTokLiveRun.Begin(TikTokSteps.CreatorInfo);
        await run.Budget.RunAsync("1 ReadsCreatorInfo", 1, run.ReadsCreatorInfoAsync);
    }

    [Fact]
    public async Task UploadsToTheInboxAndReadsStatus()
    {
        var run = TikTokLiveRun.Begin(TikTokSteps.InboxUpload, "VIDEO_FILE");
        await run.Budget.RunAsync("2 UploadsToTheInboxAndReadsStatus", 2, run.UploadsToTheInboxAsync, timeFactor: 5);
    }

    [Fact]
    public async Task SameKeyTwiceIsRecorded()
    {
        var run = TikTokLiveRun.Begin(TikTokSteps.SameKeyTwice, "VIDEO_FILE");
        await run.Budget.RunAsync("3 SameKeyTwiceIsRecorded", 2, run.SameKeyTwiceAsync, timeFactor: 5);
    }

    [Fact]
    public async Task PostsPrivatelyWhenAllowed()
    {
        var run = TikTokLiveRun.Begin(TikTokSteps.DirectPrivate, "VIDEO_FILE");
        Assert.SkipUnless(TikTokLiveRun.DirectAllowed(run.Suite), "Direct posting is opt-in: set LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT=1 (a private test account).");
        await run.Budget.RunAsync("4 PostsPrivatelyWhenAllowed", 3, run.PostsPrivatelyAsync, timeFactor: 5);
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = TikTokLiveRun.Begin(TikTokSteps.BadToken);
        await run.Budget.RunAsync("5 RejectsABadToken", 1, run.RejectsABadTokenAsync);
    }
}
