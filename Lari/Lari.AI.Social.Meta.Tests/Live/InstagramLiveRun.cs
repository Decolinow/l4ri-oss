using Lari.AI.LiveSuites;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Live;

/// <summary>Step names of the Instagram live suite.</summary>
internal static class InstagramSteps
{
    public const string ContainerAndStatus = "container-and-status";
    public const string RetryReusesContainer = "retry-reuses-container";
    public const string BadToken = "bad-token";

    public static readonly string[] All = [ContainerAndStatus, RetryReusesContainer, BadToken];

    /// <summary>Steps that publish nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [BadToken];
}

/// <summary>Throws before a request is sent, once, for the media-publish call: it simulates a connection failure that left the outcome unknown.</summary>
internal sealed class FailPublishOnceHandler : DelegatingHandler
{
    private int _failed;

    /// <summary>When true the next media-publish call fails once; off by default so only the retry scenario simulates a failure.</summary>
    public bool FailOnce { get; set; }

    public List<string> Calls { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var leaf = request.RequestUri?.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        // Only the shape of the route is kept: ids never enter the log.
        lock (Calls) Calls.Add($"{request.Method} {(leaf.All(char.IsDigit) ? "<id>" : leaf)}");
        if (FailOnce && leaf == "media_publish" && Interlocked.Exchange(ref _failed, 1) == 0)
        {
            throw new HttpRequestException("Simulated failure before the request was sent (live suite).");
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// The configuration and shared state of one run of the Instagram live suite. Instagram publishes immediately and has no delete
/// API in the adapter, so every scenario that publishes needs <c>LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST=1</c> (checked in
/// the test and again in the scenario), is limited by <c>_MAX_ACTIONS</c>, and leaves one post on the dedicated private
/// test account that the operator archives by hand; the run reports it as a leftover placeholder.
/// </summary>
internal sealed class InstagramLiveRun
{
    public const string TenantId = "live-test";
    public const string BadToken = "invalid-token-not-real-0123456789";
    public const int DefaultMaxActions = 6;

    private static readonly Lazy<InstagramLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private InstagramLiveRun(LiveSuite suite, MetaFakeGraph? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
    }

    public static InstagramLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public MetaFakeGraph? Fake { get; }

    public static InstagramLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "instagram", env, InstagramSteps.All, InstagramSteps.Free,
            dryDefaults: new Dictionary<string, string>
            {
                ["USER_ID"] = "17841400000000001",
                ["IMAGE_URL"] = "https://images.invalid/l4ri-test.jpg"
            },
            secretSuffixes: ["API_KEY", "USER_ID"]);
        return new InstagramLiveRun(suite, suite.DryRun ? new MetaFakeGraph() : null);
    }

    public static InstagramLiveRun Begin(string step, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, ["USER_ID", .. required]);
        return run;
    }

    private (ServiceProvider Provider, FailPublishOnceHandler Log) Build(string? token = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Modules:instagram:ApiBaseUrl"] = Suite.BaseUrl("https://graph.facebook.com", MetaLiveRun.DryBaseUrl),
            ["Modules:instagram:AccessToken"] = token ?? Suite.ApiKey,
            ["Modules:instagram:IgUserId"] = Suite.Variable("USER_ID"),
            ["Modules:instagram:RequestTimeoutSeconds"] = "30",
        };
        if (Suite.Variable("API_VERSION") is { } version) values["Modules:instagram:ApiVersion"] = version;
        if (Suite.DryRun) values["Modules:instagram:ContainerPollIntervalSeconds"] = "0";

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var log = new FailPublishOnceHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInstagram(configuration);
        var storage = LiveMediaStorage.FromBytes("live-image", "image/jpeg", LiveMediaStorage.TinyPng(), Suite.Variable("IMAGE_URL"));
        services.AddSingleton<IStorageUsageResolver>(new LiveStorageResolver(storage));
        services.AddHttpClient<IInstagramClient, InstagramGraphApiClient>().AddHttpMessageHandler(() => log);
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        return (services.BuildServiceProvider(), log);
    }

    private static PublishableContent Content() => new(
        "instagram", $"l4ri live contract check {Guid.NewGuid():N}", ["live-image"],
        IdempotencyKey: $"l4ri-live-{Guid.NewGuid():N}", TenantId: TenantId);

    private static InstagramContentPublishingAdapter Publisher(ServiceProvider p)
        => p.GetServices<IContentPublishingAdapter>().OfType<InstagramContentPublishingAdapter>().Single();

    /// <summary>Publishes one image to the test account and reads the status adapter and the permalink.</summary>
    public async Task ContainerAndStatusAsync(LiveScenario s)
    {
        LivePublicPost.Enforce(Suite);
        var (provider, _) = Build();
        using (provider)
        {
            var content = Content();
            var published = await Publisher(provider).PublishAsync(content, s.Token);
            Assert.True(published.IsSuccess, $"Instagram refused the publish: {published.ErrorCode}.");
            Assert.False(string.IsNullOrWhiteSpace(published.ExternalPostId));
            Report.Observe(s, InstagramSteps.ContainerAndStatus, "publish", $"accepted; id_length={published.ExternalPostId!.Length}");
            Report.Observe(s, InstagramSteps.ContainerAndStatus, "leftover", "1 post stays on the test account (no delete API): archive it by hand");

            var status = await provider.GetRequiredService<InstagramPublishingStatusAdapter>().GetStatusAsync(
                new PublishingStatusRequest("instagram", published.ExternalPostId!, content.PlatformMetadata, TenantId), s.Token);
            Report.Observe(s, InstagramSteps.ContainerAndStatus, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
            Report.Observe(s, InstagramSteps.ContainerAndStatus, "permalink", status.PermalinkUrl is null ? "none" : "present (not recorded)");
            Report.Observe(s, InstagramSteps.ContainerAndStatus, "graph_version", Suite.Variable("API_VERSION") ?? "adapter default (v19.0)");
        }
    }

    /// <summary>
    /// The first media-publish call fails before it is sent (simulated, so nothing is published by it); the second call with the
    /// same key shows whether the adapter reuses the container. Observed, not asserted: the post stays on the test account.
    /// </summary>
    public async Task RetryReusesContainerAsync(LiveScenario s)
    {
        LivePublicPost.Enforce(Suite);
        var (provider, log) = Build();
        using (provider)
        {
            log.FailOnce = true;
            var content = Content();
            var publisher = Publisher(provider);
            var first = await publisher.PublishAsync(content, s.Token);
            Report.Observe(s, InstagramSteps.RetryReusesContainer, "first_call", first.IsSuccess ? "accepted" : $"refused; code={first.ErrorCode}");
            var second = await publisher.PublishAsync(content, s.Token);
            Report.Observe(s, InstagramSteps.RetryReusesContainer, "second_call_same_key", second.IsSuccess ? $"accepted; id_length={second.ExternalPostId!.Length}" : $"refused; code={second.ErrorCode}");
            string[] calls;
            lock (log.Calls) calls = log.Calls.ToArray();
            Report.Observe(s, InstagramSteps.RetryReusesContainer, "container_creations", calls.Count(c => c == "POST media").ToString());
            Report.Observe(s, InstagramSteps.RetryReusesContainer, "leftover", "at most 1 post stays on the test account: archive it by hand");
            // The first call is the simulated failure: it must not have published anything.
            Assert.False(first.IsSuccess);
        }
    }

    /// <summary>A deliberately invalid token must give a stable code and no token in the message.</summary>
    public async Task RejectsABadTokenAsync(LiveScenario s)
    {
        var (provider, _) = Build(BadToken);
        using (provider)
        {
            var result = await Publisher(provider).PublishAsync(Content(), s.Token);

            Assert.False(result.IsSuccess);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
            Assert.DoesNotContain(BadToken, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
            Report.ObserveFailure(s, InstagramSteps.BadToken, "bad_token_publish", result.ErrorCode, result.ErrorDescription);
            s.Note("token_not_in_message=true");
        }
    }
}
