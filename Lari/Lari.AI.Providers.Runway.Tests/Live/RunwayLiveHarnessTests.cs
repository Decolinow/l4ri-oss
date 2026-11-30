using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests.Live;

/// <summary>
/// Offline tests of the Runway live suite itself. They always run (no key, no network, no process environment): the dry run
/// executes every scenario against the fake upstream, and the guards of the shared <see cref="LiveSuite"/> (gate, the
/// declared render cost, cost cap, steps, redaction, no path to a real host) are checked directly.
/// </summary>
public sealed class RunwayLiveHarnessTests
{
    private const string TestKey = "test-key-0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Enabled(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_RUNWAY", "1"), ("LARI_TEST_LIVE_RUNWAY_API_KEY", TestKey), .. extra];

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverTheFakeUpstreamWithTheDefaultCap()
    {
        var run = RunwayLiveRun.Create(Env(("LARI_TEST_LIVE_RUNWAY_DRYRUN", "1")));

        await LiveXunit.RunAsync(run.Suite, "1 SubmitsAJobAndReadsItsStatus", run.RenderCostUsd!.Value, run.SubmitAndReadStatusAsync);
        await LiveXunit.RunAsync(run.Suite, "2 WaitsForTheRenderAndDownloadsIt", run.RenderCostUsd!.Value, run.RenderAndDownloadAsync);
        await LiveXunit.RunAsync(run.Suite, "3 RejectsABadKey", 0m, run.RejectsABadKeyAsync);

        Assert.Equal(0.05m, run.Suite.MaxCostUsd);
        Assert.Equal(0.02m, run.Suite.Spent);
        Assert.NotEmpty(run.Fake!.Requests);
        Assert.All(run.Fake.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Requests.Count, run.Suite.RequestCount);
    }

    [Fact]
    public async Task ATinyCapSendsNoRequestAtAll()
    {
        var run = RunwayLiveRun.Create(Env(("LARI_TEST_LIVE_RUNWAY_DRYRUN", "1"), ("LARI_TEST_LIVE_RUNWAY_MAX_COST_USD", "0.000001")));

        Assert.False(run.Suite.Gate("submit", run.RenderCostUsd!.Value, "COST_USD").CanRun);
        await Assert.ThrowsAsync<LiveStopException>(() => run.Suite.RunAsync("1 SubmitsAJobAndReadsItsStatus", run.RenderCostUsd!.Value, run.SubmitAndReadStatusAsync));

        Assert.Empty(run.Fake!.Requests);
        Assert.Equal(0m, run.Suite.Spent);
    }

    [Fact]
    public void ThePaidScenariosStaySkippedUntilTheRenderCostIsDeclaredAndTheCapCoversIt()
    {
        var noCost = RunwayLiveRun.Create(Env(Enabled())).Suite;
        var cheapCap = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_COST_USD", "0.60")))).Suite;
        var covered = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_COST_USD", "0.60"), ("LARI_TEST_LIVE_RUNWAY_MAX_COST_USD", "1.00")))).Suite;
        var bad = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_COST_USD", "lots"))));
        var invariant = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_COST_USD", "0.60"))));

        Assert.Contains("LARI_TEST_LIVE_RUNWAY_COST_USD", noCost.Gate("submit", 0m, "COST_USD").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_RUNWAY_MAX_COST_USD", cheapCap.Gate("submit", 0.60m, "COST_USD").SkipReason);
        Assert.True(covered.Gate("submit", 0.60m, "COST_USD").CanRun);
        Assert.Null(bad.RenderCostUsd);
        Assert.Equal(0.60m, invariant.RenderCostUsd);
    }

    [Fact]
    public void WithoutTheSwitchOrTheKeyEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = RunwayLiveRun.Create(Env()).Suite;
        var noKey = RunwayLiveRun.Create(Env(("LARI_TEST_LIVE_RUNWAY", "1"))).Suite;

        Assert.Contains("LARI_TEST_LIVE_RUNWAY=1", off.Gate("errors", 0m).SkipReason);
        Assert.Contains("LARI_TEST_LIVE_RUNWAY_API_KEY", noKey.Gate("errors", 0m).SkipReason);
        Assert.DoesNotContain(TestKey, noKey.Gate("errors", 0m).SkipReason);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_STEPS", "readonly")))).Suite;
        var submitOnly = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_STEPS", "submit")))).Suite;

        Assert.True(readOnly.Gate("errors", 0m).CanRun);
        Assert.False(readOnly.Gate("submit", 0.01m).CanRun);
        Assert.True(submitOnly.Gate("submit", 0.01m).CanRun);
        Assert.False(submitOnly.Gate("render", 0.01m).CanRun);
        Assert.Throws<InvalidOperationException>(() => RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_STEPS", "rendr")))));
    }

    [Fact]
    public void ANonHttpsBaseUrlIsRefusedAndTheDryRunNeverUsesTheRealKeyOrHost()
    {
        var live = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_BASE_URL", "http://example.invalid"))));
        var dry = RunwayLiveRun.Create(Env(Enabled(("LARI_TEST_LIVE_RUNWAY_DRYRUN", "1"), ("LARI_TEST_LIVE_RUNWAY_BASE_URL", "https://api.dev.runwayml.com"))));

        Assert.Throws<InvalidOperationException>(() => live.Options());
        Assert.True(dry.Suite.DryRun);
        Assert.Equal(LiveSuite.FakeKey, dry.Suite.ApiKey);
        Assert.Equal(RunwayLiveRun.DryBaseUrl, dry.Options().BaseUrl);
        Assert.Equal([RunwayLiveRun.DryOutputHost], dry.Options().DownloadHostAllowlist);
    }

    [Fact]
    public async Task TheDryRunRefusesARealHostBeforeARequestCanLeave()
    {
        var run = RunwayLiveRun.Create(Env(("LARI_TEST_LIVE_RUNWAY_DRYRUN", "1")));
        using var http = new HttpClient(run.Suite.CreateHandler(() => run.Fake!));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://api.dev.runwayml.com/v1/tasks/x", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Requests);
    }
}
