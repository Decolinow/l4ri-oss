using Lari.Samples.Common;
using Lari.Samples.SocialPublisher;

namespace Lari.Samples.SocialPublisher.Tests;

/// <summary>Runs the whole offline pipeline once and asserts the acceptance criteria on what it observed.</summary>
public sealed class SocialScenarioFixture : IAsyncLifetime
{
    public SocialReport Report { get; private set; } = new();

    public string Output { get; private set; } = string.Empty;

    public IReadOnlyList<string> Secrets { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        var writer = new StringWriter();
        var campaign = Campaign.Load();
        await using var harness = await SocialHarness.StartAsync(campaign, TestContext.Current.CancellationToken);
        Secrets = harness.Secrets;
        Report = await SocialScenario.RunAsync(
            harness, campaign, new SampleConsole([], writer), _ => true, TestContext.Current.CancellationToken);
        Output = writer.ToString();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class SocialPublisherTests(SocialScenarioFixture fixture) : IClassFixture<SocialScenarioFixture>
{
    private SocialReport Report => fixture.Report;

    private JobRecord Job(string post, string network)
        => Report.Jobs.Single(j => j.PostId == post && j.Network == network);

    [Fact(Timeout = 120000)]
    public void The_run_publishes_to_the_five_networks_and_reconciles_each_to_a_final_status()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        foreach (var network in Networks.All)
        {
            Assert.Contains(Report.Jobs, j => j.Network == network && j.State == JobState.Confirmed && j.RemoteStatus == "Published");
        }

        Assert.All(Report.Jobs, j => Assert.True(
            j.State is JobState.Confirmed or JobState.Stopped, $"{j.PostId}/{j.Network} ended as {j.State}."));
        Assert.Equal(7, Report.Proposals);
    }

    [Fact(Timeout = 120000)]
    public void Re_running_publishes_nothing_twice_only_because_of_the_ledger_not_the_key()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(Report.EffectsByNetwork, Report.EffectsAfterLedgerRerun);

        // No platform is documented to deduplicate by an idempotency header, so with the ledger lost every network
        // creates every post again.
        foreach (var network in Networks.All)
        {
            Assert.Equal(Report.EffectsByNetwork[network] * 2, Report.EffectsAfterLostLedger[network]);
        }
    }

    [Fact(Timeout = 120000)]
    public void A_post_without_a_key_fails_before_any_network_call()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(("missing_idempotency_key", 0), Report.MissingKey);
    }

    [Fact(Timeout = 120000)]
    public void Retry_rules_a_429_waits_the_retry_after_a_stop_is_final_and_an_unknown_outcome_reconciles_without_a_retry()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        // A 429 with Retry-After: the library exposes the wait and the runner uses it instead of its own backoff.
        Assert.Equal(2, Job("p1-text", Networks.X).Attempts);
        Assert.Equal(1, Report.EffectsByNetwork[Networks.X]);
        Assert.Contains("attempt 1: rate_limited -> Retry", fixture.Output, StringComparison.Ordinal);
        Assert.Contains("retrying in 7s (Retry-After) with the same key", fixture.Output, StringComparison.Ordinal);

        var stopped = Job("p3-video", Networks.X);
        Assert.Equal(JobState.Stopped, stopped.State);
        Assert.Equal(1, stopped.Attempts);
        Assert.Equal("media_not_supported", stopped.ErrorCode);

        // A 502 after the post was created returns no identifier and is not retryable: never retried, found by the locator.
        foreach (var (post, network) in new[] { ("p1-text", Networks.LinkedIn), ("p2-link", Networks.Facebook) })
        {
            var job = Job(post, network);
            Assert.True(job.Reconciled);
            Assert.Equal(1, job.Attempts);
        }

        Assert.Equal(1, Report.EffectsByNetwork[Networks.LinkedIn]);
        Assert.Equal(2, Report.EffectsByNetwork[Networks.Facebook]);
    }

    [Fact(Timeout = 120000)]
    public void A_failed_result_that_carries_an_identifier_is_reconciled_from_it_without_the_locator_or_a_retry()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var tiktok = Job("p3-video", Networks.TikTok);
        Assert.True(tiktok.Reconciled);
        Assert.Equal(1, tiktok.Attempts);
        Assert.Equal(JobState.Confirmed, tiktok.State);
        Assert.Equal(1, Report.EffectsByNetwork[Networks.TikTok]);
        Assert.Contains("attempt 1: upload_failed, the result carries an identifier", fixture.Output, StringComparison.Ordinal);
        Assert.Contains($"reconcile: the failed result carried {tiktok.ExternalId}", fixture.Output, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void Facebook_schedules_natively_and_the_others_wait_for_their_due_time_on_the_clock()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.True(Report.FacebookNativeScheduleSent);
        var native = Job("p1-text", Networks.Facebook);
        Assert.NotNull(native.NativeAt);
        Assert.Equal(native.NativeAt, Report.Jobs.Single(j => j.NativeAt is not null).NativeAt);

        foreach (var job in Report.Jobs.Where(j => j.NativeAt is null && j.PublishedAt is not null))
        {
            Assert.True(job.PublishedAt >= job.DueAt, $"{job.JobKey} was published before its due time.");
            Assert.True(job.PublishedAt - job.DueAt < TimeSpan.FromMinutes(5), $"{job.JobKey} was published long after its due time.");
        }
    }

    [Fact(Timeout = 120000)]
    public void A_missing_permalink_is_handled_and_never_invented()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Null(Job("p1-text", Networks.X).Permalink);
        Assert.Null(Job("p1-text", Networks.LinkedIn).Permalink);
        Assert.Null(Job("p3-video", Networks.TikTok).Permalink);
        Assert.StartsWith("https://www.youtube.com/watch?v=", Job("p3-video", Networks.YouTube).Permalink, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void Account_routing_uses_the_account_credential_and_refuses_what_it_cannot_route()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.True(Report.RoutedAccountsUsedOwnCredentials);
        Assert.Equal("network_account_routing_not_supported", Report.RoutingNotSupportedCode);
        Assert.Equal("channel_account_not_authorized", Report.StatusWithoutTenantCode);
    }

    [Fact(Timeout = 120000)]
    public void Plain_http_loopback_is_accepted_by_three_adapters_and_refused_by_the_two_that_need_https_upload_addresses()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("accepted", Report.HttpLoopback[Networks.Facebook]);
        Assert.Equal("accepted", Report.HttpLoopback[Networks.X]);
        Assert.Equal("accepted", Report.HttpLoopback[Networks.LinkedIn]);
        Assert.StartsWith("refused", Report.HttpLoopback[Networks.YouTube], StringComparison.Ordinal);
        Assert.StartsWith("refused", Report.HttpLoopback[Networks.TikTok], StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void No_credential_appears_in_the_output_and_the_stable_lines_are_printed()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.NotEmpty(fixture.Secrets);
        Assert.All(fixture.Secrets, secret => Assert.DoesNotContain(secret, fixture.Output, StringComparison.Ordinal));
        Assert.Contains("x without a key -> missing_idempotency_key (requests sent: 0)", fixture.Output, StringComparison.Ordinal);
        Assert.Contains("reconcile: found 100000000000001_0002 on the account, adopted without a retry", fixture.Output, StringComparison.Ordinal);
        Assert.Contains("Posts created upstream: facebook 2, x 1, linkedin 1, youtube 1, tiktok 1", fixture.Output, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task Two_offline_runs_print_the_same_lines()
    {
        var first = new StringWriter();
        var second = new StringWriter();

        Assert.Equal(0, await SocialPublisherApp.RunAsync([], first, SampleMode.Offline, TestContext.Current.CancellationToken));
        Assert.Equal(0, await SocialPublisherApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken));

        Assert.Equal(first.ToString(), second.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_refuses_without_the_cost_confirmation_and_never_publishes_without_the_publish_flag()
    {
        var refused = new StringWriter();
        var code = await SocialPublisherApp.RunAsync(
            [], refused, new SampleMode(SampleRunMode.Real, CostConfirmed: false), TestContext.Current.CancellationToken);
        Assert.Equal(2, code);
        Assert.Contains(SampleMode.ConfirmCostVariable, refused.ToString(), StringComparison.Ordinal);

        // Confirmed but without --publish: a dry run (or, with no credentials in the environment, a refusal). Nothing is sent.
        var dry = new StringWriter();
        var dryCode = await SocialPublisherApp.RunAsync(
            [], dry, new SampleMode(SampleRunMode.Real, CostConfirmed: true), TestContext.Current.CancellationToken);
        Assert.Contains(dryCode, new[] { 0, 2 });
        Assert.DoesNotContain("published as", dry.ToString(), StringComparison.Ordinal);
    }
}
