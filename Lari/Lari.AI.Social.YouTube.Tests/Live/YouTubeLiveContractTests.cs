using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a dedicated YouTube test channel. Without
/// <c>LARI_TEST_LIVE_YOUTUBE=1</c> and <c>LARI_TEST_LIVE_YOUTUBE_API_KEY</c> (an OAuth access token with the upload scope and,
/// for the delete, <c>youtube.force-ssl</c>) every test is skipped, never failed. The upload is always <c>private</c>, runs at
/// most once per run (1 unit of the separate <c>videos.insert</c> allocation, plus about 51 units of the general default of 10,000 per day for the delete and the status reads) and the video is deleted at the end through the adapter's
/// own delete client; the estimated quota used is recorded. Other variables: <c>_VIDEO_FILE</c> (a tiny local MP4; required by
/// the upload step), <c>_STEPS</c> (<c>private-upload-status-delete</c>, <c>bad-token</c>, <c>all</c>, <c>readonly</c>),
/// <c>_MAX_ACTIONS</c> (default 4), <c>_MAX_SECONDS</c> (default 60 per scenario; the upload gets five times that),
/// <c>_REPORT_FILE</c>, <c>_BASE_URL</c> (https only). <c>LARI_TEST_LIVE_YOUTUBE_DRYRUN=1</c> runs against a local fake on a
/// <c>.invalid</c> host. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class YouTubeLiveContractTests
{
    [Fact]
    public async Task UploadsAPrivateVideoReadsItAndDeletesIt()
    {
        var run = YouTubeLiveRun.Begin(YouTubeSteps.PrivateUploadStatusDelete, "VIDEO_FILE");
        await run.Budget.RunAsync("1 UploadsAPrivateVideoReadsItAndDeletesIt", 3, run.UploadsAPrivateVideoReadsItAndDeletesItAsync, timeFactor: 5);
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = YouTubeLiveRun.Begin(YouTubeSteps.BadToken);
        await run.Budget.RunAsync("2 RejectsABadToken", 1, run.RejectsABadTokenAsync);
    }
}
