using Xunit;

namespace Lari.AI.Social.Meta.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a dedicated Facebook test Page. Without
/// <c>LARI_TEST_LIVE_META=1</c>, <c>LARI_TEST_LIVE_META_API_KEY</c> (a Page access token) and
/// <c>LARI_TEST_LIVE_META_PAGE_ID</c> every test is skipped, never failed. The suite never publishes to the Page: every post
/// is unpublished (<c>published=false</c>), scheduled far ahead or a Reel draft, and is deleted at the end of its scenario;
/// scheduled steps run only after the delete route was proven in the same run; the one probe that could publish within minutes
/// (a schedule 3 minutes ahead) is attempted only with <c>LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST=1</c>. Other variables: <c>_STEPS</c> (the step names,
/// <c>all</c> or <c>readonly</c>), <c>_MAX_ACTIONS</c> (default 60 provider actions), <c>_MAX_SECONDS</c> (default 60 per
/// scenario, six times that for Reels), <c>_API_VERSION</c>, <c>_IMAGE_URL</c> (a public https image URL you control, for the
/// photo-by-URL steps), <c>_VIDEO_FILE</c> (a small local MP4 for the Reel steps), <c>_SPONSOR_ID</c> (a Page id for branded
/// content), <c>_SCHEDULE_HOURS</c> (default 72), <c>_REPORT_FILE</c> (appends the observations as Markdown rows) and
/// <c>_BASE_URL</c> (https only). <c>LARI_TEST_LIVE_META_DRYRUN=1</c> runs every scenario against a local fake on a
/// <c>.invalid</c> host with a fake token and no network. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class MetaLiveContractTests
{
    [Fact]
    public async Task PublishesAnUnpublishedTextPostReadsItAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.UnpublishedText);
        await run.Budget.RunAsync("1 PublishesAnUnpublishedTextPostReadsItAndDeletesIt", 4, s => run.UnpublishedPostAsync(s, MetaSteps.UnpublishedText, "text"));
    }

    [Fact]
    public async Task PublishesAnUnpublishedLinkPostReadsItAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.UnpublishedLink);
        await run.Budget.RunAsync("2 PublishesAnUnpublishedLinkPostReadsItAndDeletesIt", 4, s => run.UnpublishedPostAsync(s, MetaSteps.UnpublishedLink, "link"));
    }

    [Fact]
    public async Task PublishesAnUnpublishedPhotoByUrlReadsItAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.UnpublishedPhoto, "IMAGE_URL");
        await run.Budget.RunAsync("3 PublishesAnUnpublishedPhotoByUrlReadsItAndDeletesIt", 4, s => run.UnpublishedPostAsync(s, MetaSteps.UnpublishedPhoto, "photo"));
    }

    [Fact]
    public async Task SchedulesATextPostReadsItAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.ScheduledText);
        await run.Budget.RunAsync("4 SchedulesATextPostReadsItAndDeletesIt", 6, run.ScheduledTextAsync);
    }

    [Fact]
    public async Task SchedulesAPhotoAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.ScheduledPhoto);
        await run.Budget.RunAsync("5 SchedulesAPhotoAndDeletesIt", 5, run.ScheduledPhotoAsync);
    }

    [Fact]
    public async Task SchedulesAReelAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.ScheduledReel, "VIDEO_FILE");
        await run.Budget.RunAsync("6 SchedulesAReelAndDeletesIt", 5, run.ScheduledReelAsync, timeFactor: 6);
    }

    [Fact]
    public async Task DeletesAScheduledPostAndRecordsTheAlreadyGoneAnswer()
    {
        var run = MetaLiveRun.Begin(MetaSteps.DeleteScheduled);
        await run.Budget.RunAsync("7 DeletesAScheduledPostAndRecordsTheAlreadyGoneAnswer", 5, run.DeleteScheduledAsync);
    }

    [Fact]
    public async Task DeletesAReelDraftByItsVideoId()
    {
        var run = MetaLiveRun.Begin(MetaSteps.DeleteReel, "VIDEO_FILE");
        await run.Budget.RunAsync("8 DeletesAReelDraftByItsVideoId", 3, run.DeleteReelAsync, timeFactor: 6);
    }

    [Fact]
    public async Task UploadsAnUnpublishedPhotoAsMultipartAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.BinaryPhoto);
        await run.Budget.RunAsync("9 UploadsAnUnpublishedPhotoAsMultipartAndDeletesIt", 3, run.BinaryPhotoAsync);
    }

    [Fact]
    public async Task SendsBrandedContentOnAnUnpublishedPhotoAndRefusesTheOtherFormats()
    {
        var run = MetaLiveRun.Begin(MetaSteps.BrandedContent, "SPONSOR_ID", "IMAGE_URL");
        await run.Budget.RunAsync("10 SendsBrandedContentOnAnUnpublishedPhotoAndRefusesTheOtherFormats", 3, run.BrandedContentAsync);
    }

    [Fact]
    public async Task RefusesTheAiLabelWhereNoFieldExistsAndSendsItOnAReelDraft()
    {
        var run = MetaLiveRun.Begin(MetaSteps.AiLabel);
        await run.Budget.RunAsync("11 RefusesTheAiLabelWhereNoFieldExistsAndSendsItOnAReelDraft", 4, run.AiLabelAsync, timeFactor: 6);
    }

    [Fact]
    public async Task CompletesAReelDraftFlowReadsItAndDeletesIt()
    {
        var run = MetaLiveRun.Begin(MetaSteps.ReelDraft, "VIDEO_FILE");
        await run.Budget.RunAsync("12 CompletesAReelDraftFlowReadsItAndDeletesIt", 3, run.ReelDraftAsync, timeFactor: 6);
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = MetaLiveRun.Begin(MetaSteps.BadToken);
        await run.Budget.RunAsync("13 RejectsABadToken", 1, run.RejectsABadTokenAsync);
    }
}
