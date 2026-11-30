using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Social.X.Tests.Live;

/// <summary>
/// Opt-in live contract suite against a dedicated X test account. Without <c>LARI_TEST_LIVE_X=1</c> and
/// <c>LARI_TEST_LIVE_X_API_KEY</c> (a user-context token that is allowed to post; an app-only bearer token usually cannot) every
/// test is skipped, never failed. X has no private mode, so the three publishing tests also need
/// <c>LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST=1</c>; each post (text starting with <c>l4ri live contract check</c>) is deleted at the
/// end of its scenario. Other variables: <c>_STEPS</c> (<c>post-read-delete</c>, <c>same-key-twice</c>,
/// <c>different-keys-same-text</c>, <c>bad-token</c>, <c>all</c>, <c>readonly</c>), <c>_MAX_ACTIONS</c> (default 10),
/// <c>_MAX_SECONDS</c> (default 60 per scenario), <c>_REPORT_FILE</c>, <c>_BASE_URL</c> (https only).
/// <c>LARI_TEST_LIVE_X_DRYRUN=1</c> runs every scenario against a local fake on a <c>.invalid</c> host. See
/// docs/operations/live-provider-tests.md.
/// </summary>
public sealed class XLiveContractTests
{
    [Fact]
    public async Task PublishesAShortPostReadsItAndDeletesIt()
    {
        var run = XLiveRun.Begin(XSteps.PostReadDelete);
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("1 PublishesAShortPostReadsItAndDeletesIt", 3, s => run.Scenarios.PostReadDeleteAsync(s, XSteps.PostReadDelete));
    }

    [Fact]
    public async Task SameKeyTwiceIsRecorded()
    {
        var run = XLiveRun.Begin(XSteps.SameKeyTwice);
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("2 SameKeyTwiceIsRecorded", 2, s => run.Scenarios.SameKeyTwiceAsync(s, XSteps.SameKeyTwice));
    }

    [Fact]
    public async Task DifferentKeysWithTheSameTextAreBothForwarded()
    {
        var run = XLiveRun.Begin(XSteps.DifferentKeysSameText);
        LivePublicPost.SkipUnlessAllowed(run.Suite);
        await run.Budget.RunAsync("3 DifferentKeysWithTheSameTextAreBothForwarded", 2, s => run.Scenarios.DifferentKeysSameTextAsync(s, XSteps.DifferentKeysSameText));
    }

    [Fact]
    public async Task RejectsABadToken()
    {
        var run = XLiveRun.Begin(XSteps.BadToken);
        await run.Budget.RunAsync("4 RejectsABadToken", 1, s => run.Scenarios.RejectsABadTokenAsync(s, XSteps.BadToken));
    }
}
