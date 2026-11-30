using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.LiveSuites;
using Lari.AI.Social.Ports;
using Lari.AI.Social.X.Application;
using Lari.AI.Social.X.Infrastructure;
using Lari.AI.Social.X.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Social.X.Tests.Live;

/// <summary>Step names of the X live suite.</summary>
internal static class XSteps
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
/// The configuration and shared state of one run of the X live suite. X has no private mode for a post, so every scenario that
/// publishes needs <c>LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST=1</c> and a test account that nobody follows (protected posts if the
/// account offers it); each post is deleted at the end of its scenario with a test-only <c>DELETE /2/tweets/{id}</c> whose route
/// is to be confirmed in the live run (a failed delete is reported as a leftover). The adapter is built through
/// <c>AddX</c>, so the registered handler setup is part of what is verified.
/// </summary>
internal sealed class XLiveRun
{
    public const string DryBaseUrl = "https://" + XFakeApi.Host;
    public const int DefaultMaxActions = 10;

    private static readonly Lazy<XLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private XLiveRun(LiveSuite suite, XFakeApi? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
        Scenarios = new LiveTextPostScenarios(suite, Budget, Report, "x", Build, DeleteAsync);
    }

    public static XLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public XFakeApi? Fake { get; }

    public LiveTextPostScenarios Scenarios { get; }

    public static XLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create("x", env, XSteps.All, XSteps.Free, secretSuffixes: ["API_KEY"]);
        return new XLiveRun(suite, suite.DryRun ? new XFakeApi() : null);
    }

    public static XLiveRun Begin(string step)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m);
        return run;
    }

    private string BaseUrl => Suite.BaseUrl("https://api.x.com", DryBaseUrl);

    /// <summary>Builds the container of the X module over the live or the fake upstream.</summary>
    public LiveTextClients Build(string? token)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:x:ApiBaseUrl"] = BaseUrl,
            ["Modules:x:BearerToken"] = token ?? Suite.ApiKey,
            ["Modules:x:RequestTimeoutSeconds"] = "30",
        }).Build();
        var log = new LiveHeaderLog();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddX(configuration);
        services.AddHttpClient<IXClient, XApiClient>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.AddHttpClient<XPublishingStatusAdapter>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        var provider = services.BuildServiceProvider();
        return new LiveTextClients(
            provider,
            provider.GetServices<IContentPublishingAdapter>().OfType<XContentPublishingAdapter>().Single(),
            provider.GetRequiredService<XPublishingStatusAdapter>(),
            log);
    }

    /// <summary>Test-only cleanup: <c>DELETE /2/tweets/{id}</c> with the same token (the route is to be confirmed in the live run). Never throws past the caller's deadline handling.</summary>
    private async Task<(bool Gone, string Outcome)> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        if (!id.All(char.IsAsciiDigit) || id.Length is 0 or > 32) return (false, "not deleted: the id is not numeric");
        using var http = new HttpClient(Suite.CreateHandler(() => Fake!.Handler), disposeHandler: true) { BaseAddress = new Uri(BaseUrl) };
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/2/tweets/{id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Suite.ApiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        var gone = response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound;
        return (gone, $"HTTP {(int)response.StatusCode}{(response.StatusCode == HttpStatusCode.NotFound ? " (already gone)" : string.Empty)}");
    }
}

/// <summary>A local stand-in for the X API: the adapter's own assumption of the wire shape (from its fake-handler tests), not a recording of the service.</summary>
internal sealed class XFakeApi
{
    public const string Host = "api.x.invalid";

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _posts = [];
    private int _next;

    public XFakeApi()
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
            return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"title":"Unauthorized","type":"about:blank","status":401,"detail":"Unauthorized"}""");
        }

        var path = request.RequestUri.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/2/tweets")
        {
            using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var text = json.RootElement.GetProperty("text").GetString()!;
            lock (_gate)
            {
                if (_posts.ContainsValue(text))
                {
                    return HttpResponses.Json(HttpStatusCode.Forbidden, """{"detail":"You are not allowed to create a Tweet with duplicate content.","title":"Forbidden","status":403}""");
                }

                var id = $"18500000000000{++_next:D5}";
                _posts[id] = text;
                return WithRate(HttpResponses.Json(HttpStatusCode.Created, $$$"""{"data":{"id":"{{{id}}}","text":"x"}}"""));
            }
        }

        if (path.StartsWith("/2/tweets/", StringComparison.Ordinal))
        {
            var id = path["/2/tweets/".Length..];
            lock (_gate)
            {
                if (!_posts.ContainsKey(id)) return HttpResponses.Json(HttpStatusCode.NotFound, """{"title":"Not Found Error","status":404}""");
                if (request.Method == HttpMethod.Delete)
                {
                    _posts.Remove(id);
                    return HttpResponses.Json(HttpStatusCode.OK, """{"data":{"deleted":true}}""");
                }

                return WithRate(HttpResponses.Json(HttpStatusCode.OK, $$$"""{"data":{"id":"{{{id}}}","text":"x"}}"""));
            }
        }

        return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage WithRate(HttpResponseMessage response)
    {
        response.Headers.Add("x-rate-limit-limit", "100");
        response.Headers.Add("x-rate-limit-remaining", "99");
        response.Headers.Add("x-rate-limit-reset", "1900000000");
        return response;
    }
}
