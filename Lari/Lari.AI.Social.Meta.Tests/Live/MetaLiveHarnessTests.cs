using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Live;

/// <summary>
/// Offline tests of the Meta and Instagram live suites themselves. They always run (no token, no network, no process
/// environment): the dry run executes every scenario against the fake Graph, and the guards (gate, steps, action budget,
/// public-post confirmation, host refusal through the dependency injection container, redaction, cleanup) are checked directly.
/// </summary>
public sealed class MetaLiveHarnessTests
{
    private const string TestToken = "test-token-0123456789abcdef";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    private static (string, string)[] Meta(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_META", "1"), ("LARI_TEST_LIVE_META_API_KEY", TestToken), ("LARI_TEST_LIVE_META_PAGE_ID", "123456789012345"), .. extra];

    private static (string, string)[] Instagram(params (string, string)[] extra)
        => [("LARI_TEST_LIVE_INSTAGRAM", "1"), ("LARI_TEST_LIVE_INSTAGRAM_API_KEY", TestToken), ("LARI_TEST_LIVE_INSTAGRAM_USER_ID", "17841400000000009"), .. extra];

    [Fact]
    public async Task TheFacebookDryRunPassesEveryScenarioNeverPostsPubliclyAndLeavesNothingBehind()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1")));
        var scenario = new Func<LiveScenario, Task>[]
        {
            s => run.UnpublishedPostAsync(s, MetaSteps.UnpublishedText, "text"),
            s => run.UnpublishedPostAsync(s, MetaSteps.UnpublishedLink, "link"),
            s => run.UnpublishedPostAsync(s, MetaSteps.UnpublishedPhoto, "photo"),
            run.ScheduledTextAsync, run.ScheduledPhotoAsync, run.ScheduledReelAsync, run.DeleteScheduledAsync, run.DeleteReelAsync,
            run.BinaryPhotoAsync, run.BrandedContentAsync, run.AiLabelAsync, run.ReelDraftAsync, run.RejectsABadTokenAsync,
        };

        var index = 0;
        foreach (var body in scenario)
        {
            index++;
            await run.Suite.RunAsync($"dry {index}", 0m, body);
        }

        Assert.Empty(run.Fake!.PublicAttempts);
        Assert.Equal(0, run.Fake.LiveObjects);
        Assert.NotEmpty(run.Fake.Handler.Requests);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        Assert.Equal(run.Fake.Handler.Requests.Count, run.Suite.RequestCount);
        Assert.Contains(run.Report.Lines, l => l.Contains("delete_again"));
        Assert.Contains(run.Report.Lines, l => l.Contains("multipart_source_upload"));
        Assert.Contains(run.Report.Lines, l => l.Contains("schedule_in_window"));
        Assert.Contains(run.Report.Lines, l => l.Contains("too_far_400_days"));
    }

    [Fact]
    public async Task TheInstagramDryRunPassesEveryScenarioOverTheFake()
    {
        var run = InstagramLiveRun.Create(Env(("LARI_TEST_LIVE_INSTAGRAM_DRYRUN", "1")));

        await run.Suite.RunAsync("dry 1", 0m, run.ContainerAndStatusAsync);
        await run.Suite.RunAsync("dry 2", 0m, run.RetryReusesContainerAsync);
        await run.Suite.RunAsync("dry 3", 0m, run.RejectsABadTokenAsync);

        Assert.Equal(2, run.Fake!.InstagramPublished);
        Assert.All(run.Fake.Handler.Requests, r => Assert.EndsWith(LiveSuite.FakeHostSuffix, r.Uri!.Host));
        // The retry creates the container once: the second call reuses the remembered one.
        Assert.Contains(run.Report.Lines, l => l.Contains("container_creations") && l.Contains("| 1 |"));
    }

    [Fact]
    public async Task ScheduledStepsCreateNothingWhenTheDeleteRouteCannotBeProven()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1")));
        run.Fake!.RejectPublishes = true;

        var failure = await Assert.ThrowsAsync<LiveScenarioException>(() => run.Suite.RunAsync("dry", 0m, run.ScheduledTextAsync));

        Assert.Contains("delete route", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(run.Fake.Handler.Requests, r => r.Body.Contains("scheduled_publish_time", StringComparison.Ordinal));
        Assert.Equal(0, run.Fake.LiveObjects);
    }

    [Fact]
    public void WithoutTheSwitchTheTokenOrThePageIdEveryScenarioIsSkippedWithAReasonThatNamesTheVariable()
    {
        var off = MetaLiveRun.Create(Env()).Suite;
        var noKey = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META", "1"))).Suite;
        var noPage = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META", "1"), ("LARI_TEST_LIVE_META_API_KEY", TestToken))).Suite;

        Assert.Contains("LARI_TEST_LIVE_META=1", off.Gate("unpublished-text", 0m, "PAGE_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_META_API_KEY", noKey.Gate("unpublished-text", 0m, "PAGE_ID").SkipReason);
        Assert.Contains("LARI_TEST_LIVE_META_PAGE_ID", noPage.Gate("unpublished-text", 0m, "PAGE_ID").SkipReason);
        Assert.DoesNotContain(TestToken, noPage.Gate("unpublished-text", 0m, "PAGE_ID").SkipReason);
        Assert.Equal(0, off.RequestCount);
    }

    [Fact]
    public void StepsAreSelectableAndATypoFailsLoudly()
    {
        var readOnly = MetaLiveRun.Create(Env(Meta(("LARI_TEST_LIVE_META_STEPS", "readonly")))).Suite;
        var two = MetaLiveRun.Create(Env(Meta(("LARI_TEST_LIVE_META_STEPS", "unpublished-text,delete-reel")))).Suite;

        Assert.True(readOnly.Gate("bad-token", 0m).CanRun);
        Assert.False(readOnly.Gate("unpublished-text", 0m).CanRun);
        Assert.True(two.Gate("delete-reel", 0m).CanRun);
        Assert.False(two.Gate("scheduled-text", 0m).CanRun);
        Assert.Throws<InvalidOperationException>(() => MetaLiveRun.Create(Env(Meta(("LARI_TEST_LIVE_META_STEPS", "schedule-text")))));
    }

    [Fact]
    public void TheActionBudgetStopsBeforeAScenarioThatWouldPassTheCapAndNoRequestIsSent()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1"), ("LARI_TEST_LIVE_META_MAX_ACTIONS", "5")));

        Assert.Equal(5, run.Budget.Max);
        run.Budget.Reserve("first", 4);
        var stop = Assert.Throws<LiveStopException>(() => run.Budget.Reserve("second", 2));

        Assert.Contains("LARI_TEST_LIVE_META_MAX_ACTIONS", stop.Message);
        Assert.Equal(4, run.Budget.Used);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.Equal(60, MetaLiveRun.Create(Env()).Budget.Max);
        Assert.Equal(60, MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_MAX_ACTIONS", "0"))).Budget.Max);
    }

    [Fact]
    public async Task TheRequestCeilingStopsARunAwayLoopAndCleanupIsExempt()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1"), ("LARI_TEST_LIVE_META_MAX_ACTIONS", "1")));
        using var clients = run.Build();
        var ct = TestContext.Current.CancellationToken;
        var factory = clients.Provider.GetRequiredService<IHttpClientFactory>();
        using var http = factory.CreateClient("probe");

        for (var i = 0; i < LiveActionBudget.RequestsPerAction; i++)
        {
            using var _ = await http.GetAsync("https://graph.invalid/v27.0/1", ct);
        }

        await Assert.ThrowsAsync<LiveScenarioException>(() => http.GetAsync("https://graph.invalid/v27.0/1", ct));
        using (run.Budget.Exempt())
        {
            using var response = await http.GetAsync("https://graph.invalid/v27.0/1", ct);
            Assert.NotNull(response);
        }
    }

    [Fact]
    public async Task ARealHostRequestedThroughTheContainerIsRefusedAndTheFakeSeesNothing()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1"), ("LARI_TEST_LIVE_META_BASE_URL", "https://graph.facebook.com")));
        using var clients = run.Build();
        var factory = clients.Provider.GetRequiredService<IHttpClientFactory>();
        using var http = factory.CreateClient("IMetaGraphClient");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => http.GetAsync("https://graph.facebook.com/v27.0/me", TestContext.Current.CancellationToken));

        Assert.Contains("only hosts ending in '.invalid'", refused.Message);
        Assert.Empty(run.Fake!.Handler.Requests);
        Assert.StartsWith("https://" + MetaFakeGraph.GraphHost, MetaLiveRun.DryBaseUrl);
        Assert.Equal(LiveSuite.FakeKey, run.Suite.ApiKey);
    }

    [Fact]
    public void PublishingToTheInstagramAccountNeedsTheExplicitConfirmationAndSendsNothingWithoutIt()
    {
        var enabled = InstagramLiveRun.Create(Env(Instagram()));
        var no = InstagramLiveRun.Create(Env(Instagram(("LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST", "true"))));
        var yes = InstagramLiveRun.Create(Env(Instagram(("LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST", "1"))));
        var dry = InstagramLiveRun.Create(Env(("LARI_TEST_LIVE_INSTAGRAM_DRYRUN", "1")));

        Assert.False(LivePublicPost.Allowed(enabled.Suite));
        Assert.False(LivePublicPost.Allowed(no.Suite));
        Assert.True(LivePublicPost.Allowed(yes.Suite));
        Assert.True(LivePublicPost.Allowed(dry.Suite));
        Assert.Throws<InvalidOperationException>(() => LivePublicPost.Enforce(enabled.Suite));
        Assert.Equal("LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST", LivePublicPost.Variable(enabled.Suite));
        Assert.Equal(0, enabled.Suite.RequestCount);
    }

    [Fact]
    public async Task AnInstagramScenarioWithoutTheConfirmationThrowsBeforeAnyClientIsBuilt()
    {
        var run = InstagramLiveRun.Create(Env(Instagram()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.ContainerAndStatusAsync(new LiveScenario(run.Suite, CancellationToken.None)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RetryReusesContainerAsync(new LiveScenario(run.Suite, CancellationToken.None)));

        Assert.Equal(0, run.Suite.RequestCount);
        Assert.Equal(0, run.Budget.Requests);
    }

    [Fact]
    public void TheReportRedactsTokensAndIdsAndWritesTheFileWhenAskedTo()
    {
        var file = Path.Combine(Path.GetTempPath(), "meta-live-harness-" + Guid.NewGuid().ToString("N") + ".md");
        try
        {
            var run = MetaLiveRun.Create(Env(Meta(("LARI_TEST_LIVE_META_REPORT_FILE", file))));
            var scenario = new LiveScenario(run.Suite, CancellationToken.None);

            run.Report.ObserveFailure(scenario, "bad-token", "bad_token_publish", "190", $"Invalid token {TestToken} for page 123456789012345");

            var text = File.ReadAllText(file);
            Assert.DoesNotContain(TestToken, text);
            Assert.DoesNotContain("123456789012345", text);
            Assert.Contains("bad_token_publish", text);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task CleanupNeverThrowsAndReportsTheLeftoverByPlaceholder()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1")));
        var cleanup = new LiveCleanup(run.Budget);
        cleanup.Add("<object-1>", _ => Task.FromResult(true));
        cleanup.Add("<object-2>", _ => throw new InvalidOperationException("boom"));
        cleanup.Add("<object-3>", _ => Task.FromResult(false));

        var leftovers = await cleanup.RunAsync(run.Suite, seconds: 5);

        Assert.Equal(["<object-3>", "<object-2>"], leftovers);
        Assert.Equal(0, cleanup.Pending);
    }

    [Fact]
    public void TheThreeMinuteScheduleProbeNeedsThePublicPostConfirmation()
    {
        var live = MetaLiveRun.Create(Env(Meta()));
        var confirmed = MetaLiveRun.Create(Env(Meta(("LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST", "1"))));
        var wrong = MetaLiveRun.Create(Env(Meta(("LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST", "true"))));

        Assert.False(MetaLiveRun.TooSoonAttemptAllowed(live.Suite));
        Assert.False(MetaLiveRun.TooSoonAttemptAllowed(wrong.Suite));
        Assert.True(MetaLiveRun.TooSoonAttemptAllowed(confirmed.Suite));
        Assert.Equal("LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST", LivePublicPost.Variable(live.Suite));
        Assert.Equal(0, live.Suite.RequestCount);
    }

    [Fact]
    public void TheReportMasksLongDigitRunsOfAProviderMessage()
    {
        var run = MetaLiveRun.Create(Env(("LARI_TEST_LIVE_META_DRYRUN", "1")));
        var scenario = new LiveScenario(run.Suite, CancellationToken.None);

        run.Report.ObserveFailure(scenario, "x", "duplicate", "422", "Duplicate of 1234567890123456 and 12345678");

        Assert.DoesNotContain("1234567890123456", run.Report.Lines[0]);
        Assert.Contains("12345678", run.Report.Lines[0]);
    }
}
