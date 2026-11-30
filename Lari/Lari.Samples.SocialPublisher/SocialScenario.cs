using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.SocialPublisher;

/// <summary>What the scenario observed, for the smoke test and the JSON output.</summary>
public sealed record SocialReport
{
    /// <summary>Proposals the planner made.</summary>
    public int Proposals { get; init; }

    /// <summary>Error code of a post without a key, and the requests the upstream saw because of it (expected 0).</summary>
    public (string? Code, int Requests) MissingKey { get; init; }

    /// <summary>The jobs after the first run.</summary>
    public IReadOnlyList<JobRecord> Jobs { get; init; } = [];

    /// <summary>Posts created upstream by the first run, by network.</summary>
    public IReadOnlyDictionary<string, int> EffectsByNetwork { get; init; } = new Dictionary<string, int>();

    /// <summary>Posts created upstream after re-running with the ledger kept, by network.</summary>
    public IReadOnlyDictionary<string, int> EffectsAfterLedgerRerun { get; init; } = new Dictionary<string, int>();

    /// <summary>Posts created upstream after re-running with a lost ledger, by network.</summary>
    public IReadOnlyDictionary<string, int> EffectsAfterLostLedger { get; init; } = new Dictionary<string, int>();

    /// <summary>Whether the native Facebook post carried the schedule time and was created unpublished.</summary>
    public bool FacebookNativeScheduleSent { get; init; }

    /// <summary>The accounts used by the two routed X posts used different credentials, and neither used the host credential.</summary>
    public bool RoutedAccountsUsedOwnCredentials { get; init; }

    /// <summary>Error code of a routed post on an adapter without routing.</summary>
    public string? RoutingNotSupportedCode { get; init; }

    /// <summary>Error code of a status request with an account and no tenant.</summary>
    public string? StatusWithoutTenantCode { get; init; }

    /// <summary>Per adapter: whether a post over plain http loopback was accepted, with the error code when not.</summary>
    public IReadOnlyDictionary<string, string> HttpLoopback { get; init; } = new Dictionary<string, string>();
}

/// <summary>The scripted run of the sample. Each step prints what it did and records what it saw.</summary>
public static class SocialScenario
{
    /// <summary>Runs the whole scenario against a started harness.</summary>
    public static async Task<SocialReport> RunAsync(
        SocialHarness harness, Campaign campaign, SampleConsole console, Func<PostProposal, bool> approve, CancellationToken ct)
    {
        var provider = harness.Services;
        var clock = harness.Clock;
        var upstream = harness.Upstream;
        var start = clock.GetUtcNow();
        var report = new SocialReport();

        console.Step("The campaign-planner agent drafts the posts");
        var proposals = await CampaignPlanner.PlanAsync(provider, campaign, ct);
        console.Table(
            "proposals",
            ["Post", "Network", "Media", "Schedule"],
            proposals.Select(p => (IReadOnlyList<string>)
            [
                p.PostId, p.Network, p.MediaKey ?? "-",
                p.Native ? $"native +{(int)(p.ScheduleAt!.Value - start).TotalHours}h"
                    : p.ScheduleAt is { } at ? $"runner +{(int)(at - start).TotalMinutes}m" : "now"
            ]).ToList());
        report = report with { Proposals = proposals.Count };

        console.Step("A person approves");
        var approved = proposals.Where(approve).ToList();
        console.Line($"Approved {approved.Count} of {proposals.Count} proposals.");

        console.Step("A post without an idempotency key is refused before any network call");
        var publisher = provider.GetRequiredService<IContentPublisher>();
        var before = upstream.Requests.Count;
        var keyless = await publisher.PublishAsync(
            new PublishableContent(Networks.X, "No key on purpose.", [], null, null, IdempotencyKey: null, TenantId: SampleHostDefaults.TenantId), ct);
        var requestsCaused = upstream.Requests.Count - before;
        console.Line($"x without a key -> {keyless.ErrorCode} (requests sent: {requestsCaused})");
        report = report with { MissingKey = (keyless.ErrorCode, requestsCaused) };

        console.Step("Publish: keys, retries, schedule, reconciliation, status polling");
        var releases = new StatusReleases(upstream, clock);
        var ledgerPath = Path.Combine(harness.WorkFolder, "ledger.json");
        var ledger = new PublishLedger(ledgerPath);
        var runner = NewRunner(harness, campaign, ledger, console, releases);
        runner.BeforePublish = job => InjectFailure(upstream, job);
        runner.AfterPublish = (job, id) =>
        {
            // A video is processed for a while, and a native scheduled post is not live before its time.
            if (job.Network == Networks.YouTube)
            {
                releases.HoldUntil(id, clock.GetUtcNow().AddSeconds(45));
            }
            else if (job.NativeAt is { } at)
            {
                releases.HoldUntil(id, at);
            }

            return Task.CompletedTask;
        };
        var jobs = await runner.RunAsync(approved, start, ct);
        console.Line();
        console.Table(
            "jobs",
            ["Post", "Network", "State", "Attempts", "Remote", "Id", "Link"],
            jobs.Select(j => (IReadOnlyList<string>)
            [
                j.Record.PostId, j.Record.Network, j.Record.State + (j.Record.Reconciled ? " (reconciled)" : string.Empty),
                j.Record.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture), j.Record.RemoteStatus ?? "-",
                j.Record.ExternalId ?? "-", j.Record.Permalink ?? "(none)"
            ]).ToList());
        var firstEffects = EffectsByNetwork(upstream);
        console.Line($"Posts created upstream: {Describe(firstEffects)}");
        var nativeRequest = upstream.Requests.FirstOrDefault(r =>
            r.Platform == FakeSocialPlatform.Meta && r.Method == "POST" && r.Body.Contains("scheduled_publish_time", StringComparison.Ordinal));
        var nativeSent = nativeRequest is not null && nativeRequest.Body.Contains("\"published\":false", StringComparison.Ordinal);
        console.Line($"Facebook native schedule sent to the platform: {nativeSent}; the other networks were held by the runner until their due time.");
        report = report with { Jobs = jobs.Select(j => j.Record).ToArray(), EffectsByNetwork = firstEffects, FacebookNativeScheduleSent = nativeSent };

        console.Step("Re-running the same campaign (ledger kept) publishes nothing");
        var runnerAgain = NewRunner(harness, campaign, new PublishLedger(ledgerPath), console, releases);
        await runnerAgain.RunAsync(approved, start, ct);
        var afterLedger = EffectsByNetwork(upstream);
        console.Line($"Posts created upstream: {Describe(afterLedger)}");

        console.Step("Re-running after a lost ledger: no network deduplicates by the key");
        var lost = NewRunner(harness, campaign, new PublishLedger(null), console, releases);
        await lost.RunAsync(approved, start, ct);
        var afterLost = EffectsByNetwork(upstream);
        console.Line($"Posts created upstream: {Describe(afterLost)}");
        console.Line("Every network created its posts again. The adapters forward the key (Facebook feed posts send none), but none of the");
        console.Line("five platforms is documented to deduplicate by it, so the runner's ledger is the only protection against a duplicate.");
        report = report with { EffectsAfterLedgerRerun = afterLedger, EffectsAfterLostLedger = afterLost };

        console.Step("The native Facebook schedule comes due");
        var nativeAt = jobs.Select(j => j.Record.NativeAt).First(at => at is not null)!.Value;
        clock.SetUtcNow(nativeAt);
        releases.Release();
        console.Line($"{Stamp(start, clock)} the platform publishes the scheduled post; the runner reads the status of the jobs still unconfirmed");
        await runner.ConfirmPendingAsync(jobs, start, ct);
        var native = jobs.First(j => j.Record.NativeAt is not null).Record;
        console.Line($"facebook p1-text -> {native.State} ({native.RemoteStatus})");
        report = report with { Jobs = jobs.Select(j => j.Record).ToArray() };

        console.Step("Account routing");
        report = report with { RoutedAccountsUsedOwnCredentials = await RoutedPostsAsync(harness, publisher, console, ct) };
        var (routingCode, statusCode) = await RoutingNegativesAsync(harness, console, ct);
        report = report with { RoutingNotSupportedCode = routingCode, StatusWithoutTenantCode = statusCode };

        console.Step("Which adapters accept a plain http loopback address");
        var http = await ProbeHttpLoopbackAsync(console, ct);
        report = report with { HttpLoopback = http };

        console.Result("report", report);
        return report;
    }

    private static CampaignRunner NewRunner(
        SocialHarness harness, Campaign campaign, PublishLedger ledger, SampleConsole console, StatusReleases releases)
    {
        var provider = harness.Services;
        return new CampaignRunner(
            provider.GetRequiredService<IContentPublisher>(),
            provider.GetRequiredService<IContentPublishingStatusResolver>(),
            ledger,
            harness.Clock,
            delay: span =>
            {
                harness.Clock.Advance(span);
                releases.Release();
                return Task.CompletedTask;
            },
            new FakeUpstreamLocator(harness.Upstream),
            console,
            new RunnerOptions { CampaignId = campaign.CampaignId });
    }

    private static Task InjectFailure(FakeSocialUpstream upstream, JobRecord job)
    {
        if (job.Attempts != 1)
        {
            return Task.CompletedTask;
        }

        switch ((job.PostId, job.Network))
        {
            case ("p1-text", Networks.X):
                upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.X, FakeFailureKind.Status, 429, RetryAfterSeconds: 7));
                break;
            case ("p1-text", Networks.LinkedIn):
                upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.LinkedIn, FakeFailureKind.AfterEffect, 502));
                break;
            case ("p2-link", Networks.Facebook):
                upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.Meta, FakeFailureKind.AfterEffect, 502));
                break;
            case ("p3-video", Networks.TikTok):
                // The init succeeded and the upload of the video fails: the failed result carries the publish id.
                upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.TikTok, FakeFailureKind.Status, 503, OnUpload: true));
                break;
        }

        return Task.CompletedTask;
    }

    private static async Task<bool> RoutedPostsAsync(SocialHarness harness, IContentPublisher publisher, SampleConsole console, CancellationToken ct)
    {
        var seenBefore = harness.Fingerprints.Seen.Count;
        foreach (var account in new[] { "acct-red", "acct-blue" })
        {
            var result = await publisher.PublishAsync(
                new PublishableContent(
                    Networks.X, $"Post for {account}.", [], null,
                    new Dictionary<string, string> { [PlatformMetadataKeys.AccountId] = account },
                    IdempotencyKey: $"routing-demo.{account}", TenantId: SampleHostDefaults.TenantId),
                ct);
            console.Line($"x via {account}: {(result.IsSuccess ? "published" : result.ErrorCode)}");
        }

        var used = harness.Fingerprints.Seen.Skip(seenBefore).Where(s => s.Path == "/2/tweets").Select(s => s.Fingerprint).ToArray();
        var host = CredentialFingerprints.Of(harness.Credentials.XBearer);
        var ok = used.Length == 2 && used[0] != used[1] && !used.Contains(host)
            && used[0] == CredentialFingerprints.Of(harness.AccountTokens.Red) && used[1] == CredentialFingerprints.Of(harness.AccountTokens.Blue);
        console.Line($"Each request carried its own account's credential, not the host's: {ok} (compared by fingerprint, tokens are never printed)");
        return ok;
    }

    private static async Task<(string? RoutingCode, string? StatusCode)> RoutingNegativesAsync(
        SocialHarness harness, SampleConsole console, CancellationToken ct)
    {
        // A host that registered no credential resolver has adapters without account routing.
        var services = new ServiceCollection();
        services.AddSocialStack(
            new SocialStackOptions
            {
                BaseAddress = harness.Upstream.BaseAddress,
                Clock = harness.Clock,
                StorageRoot = Path.Combine(harness.WorkFolder, "storage-unrouted"),
                Credentials = harness.Credentials,
                Networks = [Networks.X],
                AccountRouting = false,
                RequestTimeoutSeconds = 1,
                TrustCertificate = harness.Upstream.IsTrustedCertificate
            },
            harness.Fingerprints);
        await using var unrouted = services.BuildServiceProvider();
        var before = harness.Upstream.Requests.Count;
        var refused = await unrouted.GetRequiredService<IContentPublisher>().PublishAsync(
            new PublishableContent(
                Networks.X, "Routed to an account.", [], null,
                new Dictionary<string, string> { [PlatformMetadataKeys.AccountId] = "acct-red" },
                IdempotencyKey: "routing-demo.unrouted", TenantId: SampleHostDefaults.TenantId),
            ct);
        console.Line($"x with an account, adapter without routing -> {refused.ErrorCode} (requests sent: {harness.Upstream.Requests.Count - before})");

        var snapshot = await harness.Services.GetRequiredService<IContentPublishingStatusResolver>().GetStatusAsync(
            new PublishingStatusRequest(
                Networks.X, "1900000000000000002",
                new Dictionary<string, string> { [PlatformMetadataKeys.AccountId] = "acct-red" }, TenantId: null),
            ct);
        console.Line($"status of an account-routed post without a tenant -> {snapshot.ErrorCode}");
        return (refused.ErrorCode, snapshot.ErrorCode);
    }

    private static async Task<IReadOnlyDictionary<string, string>> ProbeHttpLoopbackAsync(SampleConsole console, CancellationToken ct)
    {
        await using var plain = await FakeSocialUpstream.StartAsync(ct);
        var clock = new ManualTimeProvider();
        var services = new ServiceCollection();
        services.AddSocialStack(
            new SocialStackOptions
            {
                BaseAddress = plain.BaseAddress,
                Clock = clock,
                StorageRoot = Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N")),
                Credentials = SocialCredentials.Random(),
                RequestTimeoutSeconds = 1
            },
            new CredentialFingerprints());
        await using var provider = services.BuildServiceProvider();
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "storage-local", "meta", "x", "linkedin", "youtube", "tiktok");
        await SocialStack.PutSyntheticVideoAsync(provider, SampleHostDefaults.TenantId, "videos/launch.mp4", ct);
        var publisher = provider.GetRequiredService<IContentPublisher>();
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new List<IReadOnlyList<string>>();
        foreach (var network in Networks.All)
        {
            var video = network is Networks.YouTube or Networks.TikTok;
            var result = await publisher.PublishAsync(
                new PublishableContent(
                    network, "Probe.", video ? ["videos/launch.mp4"] : [], null,
                    network == Networks.YouTube ? new Dictionary<string, string> { [PlatformMetadataKeys.YouTube.MadeForKids] = "false" } : null,
                    IdempotencyKey: $"probe.{network}", TenantId: SampleHostDefaults.TenantId),
                ct);
            var outcome = result.IsSuccess ? "accepted" : $"refused ({result.ErrorCode})";
            results[network] = outcome;
            rows.Add([network, outcome]);
        }

        console.Table("http_loopback", ["Adapter", "http://127.0.0.1 base address"], rows);
        console.Line("The adapters do not validate the scheme of the base address. TikTok and YouTube refuse the upload address");
        console.Line("their own upstream returns unless it is https, so the offline run uses an https fake with a throwaway certificate.");
        return results;
    }

    private static Dictionary<string, int> EffectsByNetwork(FakeSocialUpstream upstream)
    {
        var counts = Networks.All.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        foreach (var id in upstream.Effects)
        {
            var network = id switch
            {
                _ when id.StartsWith("urn:li:share:", StringComparison.Ordinal) => Networks.LinkedIn,
                _ when id.StartsWith("fakevid", StringComparison.Ordinal) => Networks.YouTube,
                _ when id.StartsWith("v_pub_file", StringComparison.Ordinal) => Networks.TikTok,
                _ when id.Contains('_', StringComparison.Ordinal) => Networks.Facebook,
                _ => Networks.X
            };
            counts[network]++;
        }

        return counts;
    }

    private static string Describe(IReadOnlyDictionary<string, int> counts)
        => string.Join(", ", Networks.All.Select(n => $"{n} {counts[n]}"));

    private static string Stamp(DateTimeOffset start, TimeProvider clock) => $"[{Offset(start, clock.GetUtcNow())}]";

    private static string Offset(DateTimeOffset start, DateTimeOffset at)
    {
        var span = at - start;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"t+{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}");
    }
}

/// <summary>
/// Keeps the status of some upstream items at <c>processing</c> until a given instant on the simulated clock, the way a
/// video is processed or a scheduled post waits for its time.
/// </summary>
internal sealed class StatusReleases(FakeSocialUpstream upstream, TimeProvider clock)
{
    private readonly Dictionary<string, DateTimeOffset> _held = new(StringComparer.Ordinal);

    /// <summary>Reports <paramref name="id"/> as processing until <paramref name="until"/>.</summary>
    public void HoldUntil(string id, DateTimeOffset until)
    {
        upstream.SetStatus(id, "processing");
        _held[id] = until;
    }

    /// <summary>Publishes every held item whose time has come.</summary>
    public void Release()
    {
        foreach (var (id, until) in _held.ToArray())
        {
            if (until <= clock.GetUtcNow())
            {
                upstream.SetStatus(id, "published");
                _held.Remove(id);
            }
        }
    }
}
