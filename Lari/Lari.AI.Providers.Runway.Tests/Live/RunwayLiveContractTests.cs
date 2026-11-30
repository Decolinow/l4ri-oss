using Lari.AI.LiveSuites;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests.Live;

/// <summary>
/// Opt-in live contract suite against the real Runway API. Without <c>LARI_TEST_LIVE_RUNWAY=1</c> and
/// <c>LARI_TEST_LIVE_RUNWAY_API_KEY</c> every test is skipped, never failed. A video job costs real money and the adapter
/// has no cancel route, so a submitted job runs to completion and is billed: the two scenarios that submit one are skipped
/// until <c>LARI_TEST_LIVE_RUNWAY_COST_USD</c> (the cost of one render, no default) is set and the cap
/// <c>LARI_TEST_LIVE_RUNWAY_MAX_COST_USD</c> (default 0.05) is raised on purpose to cover it. The render scenario also needs
/// <c>LARI_TEST_LIVE_RUNWAY_WAIT=1</c> and is opt-in through <c>_STEPS</c> (submit, render, errors, all, readonly). Optional:
/// <c>_MODEL</c> (default is the adapter default), <c>_MAX_SECONDS</c> (default 60 per scenario; raise it for the render),
/// <c>_BASE_URL</c> (https only). <c>LARI_TEST_LIVE_RUNWAY_DRYRUN=1</c> runs every scenario against a local fake on an
/// <c>.invalid</c> host with a fake key and no network. See docs/operations/live-provider-tests.md.
/// </summary>
public sealed class RunwayLiveContractTests
{
    [Fact]
    public async Task SubmitsAJobAndReadsItsStatus()
    {
        var run = RunwayLiveRun.BeginPaid(RunwaySteps.Submit);
        await LiveXunit.RunAsync(run.Suite, "1 SubmitsAJobAndReadsItsStatus", run.RenderCostUsd!.Value, run.SubmitAndReadStatusAsync);
    }

    [Fact]
    public async Task WaitsForTheRenderAndDownloadsIt()
    {
        var run = RunwayLiveRun.BeginPaid(RunwaySteps.Render, "WAIT");
        Assert.SkipUnless(run.Suite.Variable("WAIT") == "1", "Set LARI_TEST_LIVE_RUNWAY_WAIT=1 to wait for the render and download it.");
        await LiveXunit.RunAsync(run.Suite, "2 WaitsForTheRenderAndDownloadsIt", run.RenderCostUsd!.Value, run.RenderAndDownloadAsync);
    }

    [Fact]
    public async Task RejectsABadKey()
    {
        var run = RunwayLiveRun.BeginFree(RunwaySteps.Errors);
        await LiveXunit.RunAsync(run.Suite, "3 RejectsABadKey", 0m, run.RejectsABadKeyAsync);
    }
}
