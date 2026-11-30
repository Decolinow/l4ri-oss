using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a dedicated, private Instagram Business or Creator test account.
/// Instagram publishes immediately and the adapter has no delete, so every publishing scenario also needs
/// <c>LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST=1</c>; each leaves one post that you archive by hand. Variables:
/// <c>LARI_TEST_LIVE_INSTAGRAM=1</c>, <c>_API_KEY</c> (access token), <c>_USER_ID</c> (Instagram account id), <c>_IMAGE_URL</c>
/// (a public https image URL you control; Instagram fetches it), <c>_STEPS</c>, <c>_MAX_ACTIONS</c> (default 6),
/// <c>_MAX_SECONDS</c>, <c>_API_VERSION</c>, <c>_REPORT_FILE</c>, <c>_BASE_URL</c> (https only). Without them every test is
/// skipped. <c>LARI_TEST_LIVE_INSTAGRAM_DRYRUN=1</c> runs against a local fake. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class InstagramLiveContractTests
{
    [Fact]
    public async Task PublishesOneImageAndReadsTheStatusAndPermalink()
    {
        var run = InstagramLiveRun.Begin(InstagramSteps.ContainerAndStatus, "IMAGE_URL");
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("1 PublishesOneImageAndReadsTheStatusAndPermalink", 2, run.ContainerAndStatusAsync, timeFactor: 3);
    }

    [Fact]
    public async Task ARetryWithTheSameKeyAfterASimulatedFailureIsRecorded()
    {
        var run = InstagramLiveRun.Begin(InstagramSteps.RetryReusesContainer, "IMAGE_URL");
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("2 ARetryWithTheSameKeyAfterASimulatedFailureIsRecorded", 3, run.RetryReusesContainerAsync, timeFactor: 3);
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = InstagramLiveRun.Begin(InstagramSteps.BadToken);
        await run.Budget.RunAsync("3 RejectsABadToken", 1, run.RejectsABadTokenAsync);
    }
}
