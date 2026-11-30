using System.Net;
using System.Text.Json;
using Lari.AI.LiveSuites;
using Lari.AI.Testing.Http;

namespace Lari.AI.Social.Meta.Tests.Live;

/// <summary>
/// A local stand-in for the Graph API used by the dry run of the Meta and Instagram live suites. It is
/// the adapters' own assumption of the wire shape, taken from their fake-handler tests, not a recording of the service. It
/// answers only on <c>.invalid</c> hosts, tracks the objects it created, and refuses (and records) any attempt to publish
/// to the Page or to Instagram that is not unpublished, scheduled or a draft, so a dry run can prove that the Facebook
/// steps never post publicly. The schedule window it enforces (10 minutes to 75 days) is an assumption of the fake only.
/// </summary>
internal sealed class MetaFakeGraph
{
    public const string GraphHost = "graph.invalid";
    public const string UploadHost = "rupload.invalid";
    public const string PageId = "100000000000001";
    public const string VideoId = "900000000000001";

    private readonly object _gate = new();
    private readonly Dictionary<string, FakeObject> _objects = [];
    private int _next;

    public MetaFakeGraph()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>When true every publish is refused (a test of the delete-route precondition).</summary>
    public bool RejectPublishes { get; set; }

    /// <summary>Requests that would have published publicly (must stay empty for Facebook).</summary>
    public List<string> PublicAttempts { get; } = [];

    /// <summary>Instagram media published by the fake (Instagram publishes immediately by design).</summary>
    public int InstagramPublished { get; private set; }

    /// <summary>Objects created and not deleted.</summary>
    public int LiveObjects { get { lock (_gate) return _objects.Values.Count(o => !o.Deleted); } }

    /// <summary>True when an object of the given kind exists and is not deleted.</summary>
    public bool Has(string kind) { lock (_gate) return _objects.Values.Any(o => o.Kind == kind && !o.Deleted); }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (uri.Host == UploadHost) return HttpResponses.Json(HttpStatusCode.OK, """{"success":true}""");
        if (uri.Host != GraphHost) return HttpResponses.Json(HttpStatusCode.NotFound, """{"error":{"message":"Unknown host","code":100}}""");
        var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        // The adapters send the token as a bearer header, an OAuth header or an access_token field of the JSON body.
        var token = request.Headers.Authorization?.Parameter
            ?? System.Text.RegularExpressions.Regex.Match(body, "\"access_token\"\\s*:\\s*\"([^\"]*)\"").Groups[1].Value;
        if (token != LiveSuite.FakeKey)
        {
            return Graph(HttpStatusCode.BadRequest, 190, "Invalid OAuth access token - Cannot parse access token");
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2) return HttpResponses.Json(HttpStatusCode.NotFound, """{"error":{"message":"Not found","code":803}}""");
        var target = segments[1];
        var leaf = segments.Length > 2 ? segments[2] : null;

        if (request.Method == HttpMethod.Delete) return Delete(target);
        if (request.Method == HttpMethod.Get) return Get(target, uri.Query);

        return leaf switch
        {
            "feed" => Publish("post", body, request),
            "photos" => Publish("post", body, request),
            "video_reels" => Reel(body),
            "media" => Container(),
            "media_publish" => InstagramPublish(),
            _ => HttpResponses.Json(HttpStatusCode.NotFound, """{"error":{"message":"Unknown route","code":100}}"""),
        };
    }

    private HttpResponseMessage Publish(string kind, string body, HttpRequestMessage request)
    {
        if (RejectPublishes) return Graph(HttpStatusCode.BadRequest, 100, "The dry run refuses every publish");
        var multipart = request.Content?.Headers.ContentType?.MediaType == "multipart/form-data";
        long? scheduled = null;
        var published = true;
        if (multipart)
        {
            published = !body.Contains("name=published", StringComparison.Ordinal)
                || !ContainsFormValue(body, "published", "false");
            scheduled = ReadFormLong(body, "scheduled_publish_time");
        }
        else
        {
            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            published = !json.RootElement.TryGetProperty("published", out var p) || p.ValueKind != JsonValueKind.False;
            if (json.RootElement.TryGetProperty("scheduled_publish_time", out var s) && s.TryGetInt64(out var seconds)) scheduled = seconds;
        }

        if (scheduled is { } at)
        {
            var delta = at - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (delta < 10 * 60 || delta > 75L * 24 * 3600)
            {
                return Graph(HttpStatusCode.BadRequest, 100, "Invalid parameter: scheduled_publish_time is out of the allowed window");
            }

            published = false;
        }

        if (published)
        {
            lock (_gate) PublicAttempts.Add(request.RequestUri!.AbsolutePath);
            return Graph(HttpStatusCode.BadRequest, 100, "The dry run refuses a public post");
        }

        var id = NewObject(kind, scheduled is not null);
        return HttpResponses.Json(HttpStatusCode.OK, $$"""{"id":"{{id}}","post_id":"{{id}}"}""");
    }

    private HttpResponseMessage Reel(string body)
    {
        using var json = JsonDocument.Parse(body);
        var phase = json.RootElement.GetProperty("upload_phase").GetString();
        if (phase == "start")
        {
            var id = NewObject("reel", false, VideoId[..^1] + (_next + 1));
            return HttpResponses.Json(HttpStatusCode.OK, $$"""{"video_id":"{{id}}","upload_url":"https://{{UploadHost}}/video-upload/v27.0/{{id}}"}""");
        }

        var videoId = json.RootElement.GetProperty("video_id").GetString()!;
        var state = json.RootElement.TryGetProperty("video_state", out var s) ? s.GetString() : null;
        if (state is "PUBLISHED" or null)
        {
            lock (_gate) PublicAttempts.Add("video_reels finish");
            return Graph(HttpStatusCode.BadRequest, 100, "The dry run refuses a public Reel");
        }

        lock (_gate)
        {
            if (_objects.TryGetValue(videoId, out var reel)) { reel.Finished = true; reel.Scheduled = state == "SCHEDULED"; }
        }

        return HttpResponses.Json(HttpStatusCode.OK, """{"success":true}""");
    }

    private HttpResponseMessage Get(string target, string query)
    {
        FakeObject? obj;
        lock (_gate) _objects.TryGetValue(target, out obj);
        if (obj is null || obj.Deleted) return Graph(HttpStatusCode.BadRequest, 100, "Unsupported get request. Object does not exist");
        if (obj.Kind == "reel")
        {
            return HttpResponses.Json(HttpStatusCode.OK, obj.Finished
                ? """{"status":{"video_status":"ready","publishing_phase":{"status":"not_started"}}}"""
                : """{"status":{"video_status":"upload_complete"}}""");
        }

        if (obj.Kind == "container") return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
        if (obj.Kind == "instagram")
        {
            return HttpResponses.Json(HttpStatusCode.OK, """{"id":"x","status_code":"FINISHED","permalink":"https://www.instagram.invalid/p/dry-run/"}""");
        }

        return HttpResponses.Json(HttpStatusCode.OK, obj.Scheduled
            ? $$"""{"id":"{{target}}","is_published":false,"scheduled_publish_time":{{DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds()}}}"""
            : $$"""{"id":"{{target}}","is_published":false}""");
    }

    private HttpResponseMessage Delete(string target)
    {
        lock (_gate)
        {
            if (_objects.TryGetValue(target, out var obj) && !obj.Deleted)
            {
                obj.Deleted = true;
                return HttpResponses.Json(HttpStatusCode.OK, """{"success":true}""");
            }
        }

        return Graph(HttpStatusCode.BadRequest, 100, "Unsupported delete request. Object does not exist");
    }

    private HttpResponseMessage Container()
    {
        var id = NewObject("container", false);
        return HttpResponses.Json(HttpStatusCode.OK, $$"""{"id":"{{id}}"}""");
    }

    private HttpResponseMessage InstagramPublish()
    {
        InstagramPublished++;
        var id = NewObject("instagram", false);
        return HttpResponses.Json(HttpStatusCode.OK, $$"""{"id":"{{id}}"}""");
    }

    private string NewObject(string kind, bool scheduled, string? id = null)
    {
        lock (_gate)
        {
            _next++;
            id ??= kind is "container" or "instagram" ? $"1790000000000{_next:D4}" : $"{PageId}_{_next}";
            _objects[id] = new FakeObject(kind) { Scheduled = scheduled };
            return id;
        }
    }

    private static HttpResponseMessage Graph(HttpStatusCode status, int code, string message)
        => HttpResponses.Json(status, $$$"""{"error":{"message":"{{{message}}}","type":"OAuthException","code":{{{code}}}}}""");

    private static bool ContainsFormValue(string body, string name, string value)
    {
        var index = body.IndexOf($"name={name}", StringComparison.Ordinal);
        if (index < 0) index = body.IndexOf($"name=\"{name}\"", StringComparison.Ordinal);
        if (index < 0) return false;
        var rest = body[index..];
        var blank = rest.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return blank >= 0 && rest[(blank + 4)..].StartsWith(value, StringComparison.Ordinal);
    }

    private static long? ReadFormLong(string body, string name)
    {
        var index = body.IndexOf($"name={name}", StringComparison.Ordinal);
        if (index < 0) index = body.IndexOf($"name=\"{name}\"", StringComparison.Ordinal);
        if (index < 0) return null;
        var rest = body[index..];
        var blank = rest.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (blank < 0) return null;
        var value = rest[(blank + 4)..];
        var end = value.IndexOf("\r\n", StringComparison.Ordinal);
        return long.TryParse(end < 0 ? value : value[..end], out var parsed) ? parsed : null;
    }

    private sealed class FakeObject(string kind)
    {
        public string Kind { get; } = kind;
        public bool Scheduled { get; set; }
        public bool Deleted { get; set; }
        public bool Finished { get; set; }
    }
}
