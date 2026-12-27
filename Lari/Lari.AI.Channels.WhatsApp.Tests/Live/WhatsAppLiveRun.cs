using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.LiveSuites;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Live;

/// <summary>Step names of the WhatsApp live suite.</summary>
internal static class WhatsAppSteps
{
    public const string TemplateSend = "template-send";
    public const string TextSend = "text-send";
    public const string MediaResolve = "media-resolve";
    public const string BadToken = "bad-token";

    public static readonly string[] All = [TemplateSend, TextSend, MediaResolve, BadToken];

    /// <summary>Steps that send nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [MediaResolve, BadToken];
}

/// <summary>The Cloud API client of one run with the HTTP client and header log behind it.</summary>
internal sealed class WhatsAppClients(WhatsAppCloudApiClient client, HttpClient http, LiveHeaderLog headers) : IDisposable
{
    public WhatsAppCloudApiClient Client { get; } = client;

    public HttpClient Http { get; } = http;

    public LiveHeaderLog Headers { get; } = headers;

    public void Dispose() => Http.Dispose();
}

/// <summary>
/// The configuration and shared state of one run of the WhatsApp live suite. Messages go only to the recipient the operator names
/// in <c>LARI_TEST_LIVE_WHATSAPP_TO</c> (a number the operator owns and has added to the test number's allowed recipients), and
/// only with <c>LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND=1</c> (checked in the test and again in the scenario). The client is built
/// directly over a handler chain (budget, header probe, host guard in the dry run) because the module registration pins the
/// Graph host. The webhook path is a manual procedure, not part of this suite.
/// </summary>
internal sealed class WhatsAppLiveRun
{
    public const string DryBaseUrl = "https://" + WhatsAppFakeApi.Host + "/";
    public const string BadToken = "invalid-token-not-real-0123456789";
    public const int DefaultMaxActions = 6;
    public const long DefaultMaxMediaBytes = 5L * 1024 * 1024;

    private static readonly Lazy<WhatsAppLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private WhatsAppLiveRun(LiveSuite suite, WhatsAppFakeApi? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
    }

    public static WhatsAppLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public WhatsAppFakeApi? Fake { get; }

    public static WhatsAppLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "whatsapp", env, WhatsAppSteps.All, WhatsAppSteps.Free,
            dryDefaults: new Dictionary<string, string>
            {
                ["PHONE_NUMBER_ID"] = WhatsAppFakeApi.PhoneNumberId,
                ["TO"] = WhatsAppFakeApi.Recipient,
                ["MEDIA_ID"] = "dry-media-id-0001"
            },
            secretSuffixes: ["API_KEY", "PHONE_NUMBER_ID", "TO", "MEDIA_ID"]);
        return new WhatsAppLiveRun(suite, suite.DryRun ? new WhatsAppFakeApi() : null);
    }

    public static WhatsAppLiveRun Begin(string step, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, ["PHONE_NUMBER_ID", .. required]);
        return run;
    }

    private string Template => Suite.Variable("TEMPLATE") ?? "hello_world";

    private string Language => Suite.Variable("TEMPLATE_LANGUAGE") ?? "en_US";

    private string GraphVersion => Suite.Variable("API_VERSION") ?? new WhatsAppOptions().GraphApiVersion;

    private long MaxMediaBytes => long.TryParse(Suite.Variable("MAX_MEDIA_BYTES"), out var max) && max is > 0 and <= 50L * 1024 * 1024 ? max : DefaultMaxMediaBytes;

    /// <summary>Builds the Cloud API client over a handler chain that counts actions, observes headers and, in the dry run, refuses real hosts.</summary>
    public WhatsAppClients Build(string? token = null)
    {
        var baseUrl = Suite.BaseUrl("https://graph.facebook.com/", DryBaseUrl);
        if (!baseUrl.EndsWith('/')) baseUrl += "/";
        var log = new LiveHeaderLog();
        var probe = new LiveHeaderProbe(log) { InnerHandler = Suite.CreateHandler(() => Fake!.Handler) };
        var guard = Budget.CreateHandler();
        guard.InnerHandler = probe;
        var http = new HttpClient(guard) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };
        var options = Options.Create(new WhatsAppOptions
        {
            GraphApiVersion = GraphVersion,
            AccessToken = token ?? Suite.ApiKey,
            PhoneNumberId = Suite.Variable("PHONE_NUMBER_ID"),
            DefaultTemplateLanguage = Language,
        });
        return new WhatsAppClients(new WhatsAppCloudApiClient(http, options), http, log);
    }

    private void ObserveHeaders(LiveScenario s, string step, WhatsAppClients c)
    {
        Report.Observe(s, step, "rate_limit_headers", c.Headers.Headers.Count == 0 ? "none seen" : string.Join(", ", c.Headers.Headers));
        Report.Observe(s, step, "http_statuses", string.Join(",", c.Headers.Statuses));
    }

    /// <summary>Records the HTTP status and the numeric Meta error code of a refused call; the message is shortened and redacted.</summary>
    private void ObserveApiError(LiveScenario s, string step, string what, WhatsAppCloudApiException ex)
    {
        var (code, subcode, type) = ReadError(ex.ResponseBody);
        Report.Observe(s, step, what, $"HTTP {(int)ex.StatusCode}; meta_code={code}; meta_subcode={subcode}; type={type}");
    }

    private static (string Code, string Subcode, string Type) ReadError(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("error", out var error))
            {
                string Num(string name) => error.TryGetProperty(name, out var v) ? v.ToString() : "none";
                return (Num("code"), Num("error_subcode"), Num("type"));
            }
        }
        catch (JsonException)
        {
        }

        return ("none", "none", "none");
    }

    /// <summary>Sends the approved template (it opens the conversation outside the 24-hour window) to the operator's own number.</summary>
    public async Task SendsATemplateAsync(LiveScenario s)
    {
        const string step = WhatsAppSteps.TemplateSend;
        LiveSend.Enforce(Suite);
        using var c = Build();
        Report.Observe(s, step, "graph_version_sent", GraphVersion);
        Report.Observe(s, step, "template", $"{Template}/{Language}");
        WhatsAppSendResponse response;
        try
        {
            response = await c.Client.SendTemplateAsync(Suite.Variable("TO")!, Template, Language, null, null, null, s.Token);
        }
        catch (WhatsAppCloudApiException ex)
        {
            ObserveApiError(s, step, "template_refused", ex);
            throw new LiveScenarioException($"The template send was refused: HTTP {(int)ex.StatusCode}. Check the template name, its language and the allowed recipient list.");
        }

        var id = response.Messages?.FirstOrDefault()?.Id;
        Assert.False(string.IsNullOrWhiteSpace(id));
        Report.Observe(s, step, "template_send", $"accepted; message_id_length={id!.Length}");
        ObserveHeaders(s, step, c);
    }

    /// <summary>Sends a text: inside an open service window it is accepted, otherwise the policy error Meta returns is recorded (not asserted).</summary>
    public async Task SendsATextAsync(LiveScenario s)
    {
        const string step = WhatsAppSteps.TextSend;
        LiveSend.Enforce(Suite);
        using var c = Build();
        try
        {
            var response = await c.Client.SendTextAsync(Suite.Variable("TO")!, $"l4ri live contract check {Guid.NewGuid():N}", null, s.Token);
            Report.Observe(s, step, "text_send", $"accepted inside the service window; message_id_length={response.Messages?.FirstOrDefault()?.Id?.Length ?? 0}");
        }
        catch (WhatsAppCloudApiException ex)
        {
            ObserveApiError(s, step, "text_send_policy_error", ex);
        }

        ObserveHeaders(s, step, c);
    }

    /// <summary>Resolves a media id the operator sent from the phone and downloads it with the size limit; records the CDN host and sizes.</summary>
    public async Task ResolvesAndDownloadsMediaAsync(LiveScenario s)
    {
        const string step = WhatsAppSteps.MediaResolve;
        using var c = Build();
        var info = await c.Client.ResolveMediaAsync(Suite.Variable("MEDIA_ID")!, s.Token);
        Assert.False(string.IsNullOrWhiteSpace(info.Url));
        var host = Uri.TryCreate(info.Url, UriKind.Absolute, out var uri) ? uri.Host : "not an absolute URL";
        Report.Observe(s, step, "media_info", $"mime={info.MimeType}; declared_bytes={info.FileSizeBytes?.ToString() ?? "none"}");
        Report.Observe(s, step, "cdn_host", host);
        Report.Observe(s, step, "token_sent_to_cdn_host", "yes (the client sends the bearer token to the temporary URL)");

        var bytes = await c.Client.DownloadMediaAsync(info.Url, MaxMediaBytes, s.Token);
        Assert.NotEmpty(bytes);
        Assert.True(bytes.LongLength <= MaxMediaBytes);
        Report.Observe(s, step, "download", $"{bytes.LongLength} bytes within the limit of {MaxMediaBytes}");
        ObserveHeaders(s, step, c);
    }

    /// <summary>A deliberately invalid token must be refused, without the token in the exception, and nothing is sent.</summary>
    public async Task RejectsABadTokenAsync(LiveScenario s)
    {
        using var c = Build(BadToken);
        var error = await Assert.ThrowsAsync<WhatsAppCloudApiException>(
            () => c.Client.SendTemplateAsync(Suite.Variable("TO")!, Template, Language, null, null, null, s.Token));

        Assert.DoesNotContain(BadToken, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(BadToken, error.ResponseBody, StringComparison.Ordinal);
        ObserveApiError(s, WhatsAppSteps.BadToken, "bad_token_send", error);
        s.Note("token_not_in_message=true");
    }
}

/// <summary>A local stand-in for the WhatsApp Cloud API: the client's own assumption of the wire shape (from its fake-handler tests), not a recording of the service.</summary>
internal sealed class WhatsAppFakeApi
{
    public const string Host = "graph.invalid";
    public const string MediaHost = "media.invalid";
    public const string PhoneNumberId = "100000000000009";
    public const string Recipient = "15550000001";

    private readonly object _gate = new();
    private int _next;

    public WhatsAppFakeApi()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>When true a text is accepted (the 24-hour window is open); otherwise a policy error is returned.</summary>
    public bool ServiceWindowOpen { get; set; }

    /// <summary>Messages the fake accepted.</summary>
    public int Accepted { get; private set; }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
        {
            return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid OAuth access token - Cannot parse access token","type":"OAuthException","code":190,"fbtrace_id":"dry"}}""");
        }

        if (uri.Host == MediaHost)
        {
            return HttpResponses.Bytes([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46], "image/jpeg");
        }

        if (uri.Host != Host) return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
        var path = uri.AbsolutePath;
        if (request.Method == HttpMethod.Post && path.EndsWith("/messages", StringComparison.Ordinal))
        {
            using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var to = json.RootElement.GetProperty("to").GetString();
            if (to != Recipient)
            {
                return HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":{"message":"(#131030) Recipient phone number not in allowed list","type":"OAuthException","code":131030,"fbtrace_id":"dry"}}""");
            }

            var type = json.RootElement.GetProperty("type").GetString();
            if (type == "text" && !ServiceWindowOpen)
            {
                return HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":{"message":"(#131047) Re-engagement message","type":"OAuthException","code":131047,"fbtrace_id":"dry"}}""");
            }

            int n;
            lock (_gate) { n = ++_next; Accepted++; }
            return HttpResponses.Json(HttpStatusCode.OK, $$$"""{"messaging_product":"whatsapp","contacts":[{"input":"{{{to}}}","wa_id":"{{{to}}}"}],"messages":[{"id":"wamid.DRYRUN{{{n:D6}}}"}]}""");
        }

        if (request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains("phone_number_id=", StringComparison.Ordinal))
        {
            return HttpResponses.Json(HttpStatusCode.OK, $$$"""{"url":"https://{{{MediaHost}}}/dl/dry-media","mime_type":"image/jpeg","file_size":10,"id":"dry-media-id-0001"}""");
        }

        return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
    }
}
