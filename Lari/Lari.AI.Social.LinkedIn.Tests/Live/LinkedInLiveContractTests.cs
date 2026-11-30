using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a dedicated LinkedIn test member or organization. Without
/// <c>LARI_TEST_LIVE_LINKEDIN=1</c>, <c>LARI_TEST_LIVE_LINKEDIN_API_KEY</c> (an access token with the sharing scope) and
/// <c>LARI_TEST_LIVE_LINKEDIN_AUTHOR_URN</c> every test is skipped, never failed. The adapter publishes with public
/// visibility, so the three publishing tests also need <c>LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST=1</c>; each post (text
/// starting with <c>l4ri live contract check</c>) is deleted at the end of its scenario. Other variables: <c>_STEPS</c>
/// (<c>post-read-delete</c>, <c>same-key-twice</c>, <c>different-keys-same-text</c>, <c>bad-token</c>, <c>all</c>,
/// <c>readonly</c>), <c>_API_VERSION</c> (the <c>LinkedIn-Version</c> header value, default <c>202401</c>), <c>_MAX_ACTIONS</c>
/// (default 10), <c>_MAX_SECONDS</c> (default 60 per scenario), <c>_REPORT_FILE</c>, <c>_BASE_URL</c> (https only).
/// <c>LARI_TEST_LIVE_LINKEDIN_DRYRUN=1</c> runs every scenario against a local fake on a <c>.invalid</c> host. See
/// docs/operations/live-provider-tests.md.
/// </summary>
public sealed class LinkedInLiveContractTests
{
    [Fact]
    public async Task PublishesAShortPostReadsItAndDeletesIt()
    {
        var run = LinkedInLiveRun.Begin(LinkedInSteps.PostReadDelete);
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("1 PublishesAShortPostReadsItAndDeletesIt", 3, s => run.Scenarios.PostReadDeleteAsync(s, LinkedInSteps.PostReadDelete));
    }

    [Fact]
    public async Task SameKeyTwiceIsRecorded()
    {
        var run = LinkedInLiveRun.Begin(LinkedInSteps.SameKeyTwice);
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("2 SameKeyTwiceIsRecorded", 2, s => run.Scenarios.SameKeyTwiceAsync(s, LinkedInSteps.SameKeyTwice));
    }

    [Fact]
    public async Task DifferentKeysWithTheSameTextAreBothForwarded()
    {
        var run = LinkedInLiveRun.Begin(LinkedInSteps.DifferentKeysSameText);
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("3 DifferentKeysWithTheSameTextAreBothForwarded", 2, s => run.Scenarios.DifferentKeysSameTextAsync(s, LinkedInSteps.DifferentKeysSameText));
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = LinkedInLiveRun.Begin(LinkedInSteps.BadToken);
        await run.Budget.RunAsync("4 RejectsABadToken", 1, s => run.Scenarios.RejectsABadTokenAsync(s, LinkedInSteps.BadToken));
    }
}
