using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.LiveSuites;
using Lari.AI.Social.LinkedIn.Application;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Lari.AI.Social.LinkedIn.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Social.LinkedIn.Tests.Live;

/// <summary>Step names of the LinkedIn live suite.</summary>
internal static class LinkedInSteps
{
    public const string PostReadDelete = "post-read-delete";
    public const string SameKeyTwice = "same-key-twice";
    public const string DifferentKeysSameText = "different-keys-same-text";
    public const string BadToken = "bad-token";

    public static readonly string[] All = [PostReadDelete, SameKeyTwice, DifferentKeysSameText, BadToken];

    /// <summary>Steps that publish nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [BadToken];
}

/// <summary>
/// The configuration and shared state of one run of the LinkedIn live suite. The adapter publishes with PUBLIC visibility and
/// has no private mode, so every scenario that publishes needs <c>LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST=1</c> and a test
/// member or organization that nobody follows; each post is deleted at the end of its scenario with a test-only
/// <c>DELETE /v2/ugcPosts/{urn}</c> whose route is to be confirmed in the live run (a failed delete is reported as a leftover).
/// The adapter is built through <c>AddLinkedIn</c>, so the registered handler setup is part of what is verified.
/// </summary>
internal sealed partial class LinkedInLiveRun
{
    public const string DryBaseUrl = "https://" + LinkedInFakeApi.Host;
    public const int DefaultMaxActions = 10;

    private static readonly Lazy<LinkedInLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private LinkedInLiveRun(LiveSuite suite, LinkedInFakeApi? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
        Scenarios = new LiveTextPostScenarios(
            suite, Budget, Report, "linkedin", Build, DeleteAsync,
            [("linkedin_version_header_sent", ApiVersion), ("visibility_sent_by_adapter", "PUBLIC")]);
    }

    public static LinkedInLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public LinkedInFakeApi? Fake { get; }

    public LiveTextPostScenarios Scenarios { get; }

    private string ApiVersion => Suite.Variable("API_VERSION") ?? new LinkedInOptions().ApiVersion;

    public static LinkedInLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "linkedin", env, LinkedInSteps.All, LinkedInSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["AUTHOR_URN"] = "urn:li:person:dryrunauthor01" },
            secretSuffixes: ["API_KEY", "AUTHOR_URN"]);
        return new LinkedInLiveRun(suite, suite.DryRun ? new LinkedInFakeApi() : null);
    }

    public static LinkedInLiveRun Begin(string step)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, "AUTHOR_URN");
        return run;
    }

    private string BaseUrl => Suite.BaseUrl("https://api.linkedin.com", DryBaseUrl);

    /// <summary>Builds the container of the LinkedIn module over the live or the fake upstream.</summary>
    public LiveTextClients Build(string? token)
    {
        var values = new Dictionary<string, string?>
        {
            ["Modules:linkedin:ApiBaseUrl"] = BaseUrl,
            ["Modules:linkedin:AccessToken"] = token ?? Suite.ApiKey,
            ["Modules:linkedin:AuthorUrn"] = Suite.Variable("AUTHOR_URN"),
            ["Modules:linkedin:RequestTimeoutSeconds"] = "30",
        };
        if (Suite.Variable("API_VERSION") is { } version) values["Modules:linkedin:ApiVersion"] = version;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var log = new LiveHeaderLog();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLinkedIn(configuration);
        services.AddHttpClient<ILinkedInClient, LinkedInApiClient>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.AddHttpClient<LinkedInPublishingStatusAdapter>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        var provider = services.BuildServiceProvider();
        return new LiveTextClients(
            provider,
            provider.GetServices<IContentPublishingAdapter>().OfType<LinkedInContentPublishingAdapter>().Single(),
            provider.GetRequiredService<LinkedInPublishingStatusAdapter>(),
            log);
    }

    /// <summary>Test-only cleanup: <c>DELETE /v2/ugcPosts/{urn}</c> with the same token (the route is to be confirmed in the live run).</summary>
    private async Task<(bool Gone, string Outcome)> DeleteAsync(string urn, CancellationToken cancellationToken)
    {
        if (!UrnPattern().IsMatch(urn)) return (false, "not deleted: the id is not a post URN");
        using var http = new HttpClient(Suite.CreateHandler(() => Fake!.Handler), disposeHandler: true) { BaseAddress = new Uri(BaseUrl) };
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/v2/ugcPosts/{Uri.EscapeDataString(urn)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Suite.ApiKey);
        request.Headers.Add("X-Restli-Protocol-Version", "2.0.0");
        request.Headers.Add("LinkedIn-Version", ApiVersion);
        using var response = await http.SendAsync(request, cancellationToken);
        var gone = response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
        return (gone, $"HTTP {(int)response.StatusCode}{(response.StatusCode == HttpStatusCode.NotFound ? " (already gone)" : string.Empty)}");
    }

    [GeneratedRegex(@"^urn:li:(?:share|ugcPost):[0-9]{1,32}\z")]
    private static partial Regex UrnPattern();
}

/// <summary>A local stand-in for the LinkedIn API: the adapter's own assumption of the wire shape (from its fake-handler tests), not a recording of the service.</summary>
internal sealed class LinkedInFakeApi
{
    public const string Host = "api.linkedin.invalid";

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _posts = [];
    private int _next;

    public LinkedInFakeApi()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>Posts created and not deleted.</summary>
    public int LivePosts { get { lock (_gate) return _posts.Count; } }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (request.RequestUri!.Host != Host) return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
        if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
        {
            return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"serviceErrorCode":65600,"message":"Invalid access token","status":401}""");
        }

        if (!request.Headers.Contains("LinkedIn-Version") || !request.Headers.Contains("X-Restli-Protocol-Version"))
        {
            return HttpResponses.Json(HttpStatusCode.BadRequest, """{"message":"Missing version headers","status":400}""");
        }

        var path = request.RequestUri.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/v2/ugcPosts")
        {
            using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            // The adapter names the member comLinkedinUgcShareContent; LinkedIn's documentation writes com.linkedin.ugc.ShareContent.
            // Whether the service accepts the adapter's spelling is to be confirmed in the live run, so the fake reads either one.
            var text = json.RootElement.GetProperty("specificContent").EnumerateObject().First().Value
                .GetProperty("shareCommentary").GetProperty("text").GetString()!;
            lock (_gate)
            {
                if (_posts.ContainsValue(text))
                {
                    return HttpResponses.Json(HttpStatusCode.UnprocessableEntity, """{"message":"Content is a duplicate","status":422}""");
                }

                var urn = $"urn:li:share:70000000000000{++_next:D5}";
                _posts[urn] = text;
                var response = HttpResponses.Json(HttpStatusCode.Created, $$$"""{"id":"{{{urn}}}"}""");
                response.Headers.Add("x-restli-id", urn);
                return response;
            }
        }

        if (path.StartsWith("/v2/ugcPosts/", StringComparison.Ordinal))
        {
            var urn = Uri.UnescapeDataString(path["/v2/ugcPosts/".Length..]);
            lock (_gate)
            {
                if (!_posts.ContainsKey(urn)) return HttpResponses.Json(HttpStatusCode.NotFound, """{"message":"Not found","status":404}""");
                if (request.Method == HttpMethod.Delete)
                {
                    _posts.Remove(urn);
                    return HttpResponses.Status(HttpStatusCode.NoContent);
                }

                return HttpResponses.Json(HttpStatusCode.OK, $$$"""{"id":"{{{urn}}}"}""");
            }
        }

        return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
    }
}
