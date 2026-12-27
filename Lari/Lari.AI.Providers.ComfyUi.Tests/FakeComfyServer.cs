using System.Net;
using System.Text.Json.Nodes;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.ComfyUi.Tests;

/// <summary>A scripted stand-in for a ComfyUI server: no network and no GPU.</summary>
internal sealed class FakeComfyServer
{
    private readonly object _gate = new();
    private int _historyCalls;

    public FakeComfyServer()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>The fixture served by the n-th history call (0-based); the last entry repeats.</summary>
    public IReadOnlyList<string> History { get; set; } = ["history-success.json"];

    public string Queue { get; set; } = "queue-empty.json";

    /// <summary>When true and no queue override is set, the last submitted job is listed as running.</summary>
    public bool ListSubmittedJob { get; set; }

    /// <summary>Replaces the queue fixture content outright (for cancellation scenarios that name the job).</summary>
    public Func<string, string>? QueueFor { get; set; }

    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public byte[] Image { get; set; } = FixtureFile.ReadBytes("output.png");

    public string? LastPromptId { get; private set; }

    public JsonObject? LastSubmitBody { get; private set; }

    public int HistoryCalls => _historyCalls;

    public int ReferenceUploads { get; private set; }

    public int ReferenceDeletes { get; private set; }

    public string? LastReferenceId { get; private set; }

    public List<string> OutputDeletes { get; } = [];

    public bool FailOutputDelete { get; set; }

    public IEnumerable<RecordedRequest> Posts(string path)
        => Handler.Requests.ToArray().Where(r => r.Method == HttpMethod.Post && r.Uri!.AbsolutePath == path);

    public ComfyUiImageGenerationClient Client(
        ComfyUiOptions? options = null,
        ComfyUiHostPolicy? policy = null,
        ComfyUiConcurrencyGate? gate = null,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
        => new(
            options ?? ComfyUiTestSupport.Options(),
            policy ?? ComfyUiTestSupport.Policy(),
            new HttpClient(Handler),
            gate ?? new ComfyUiConcurrencyGate(),
            time,
            delay ?? ((_, _) => Task.CompletedTask),
            () => 12345);

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (Override?.Invoke(request) is { } custom)
        {
            return custom;
        }

        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path.StartsWith("/lari/references/", StringComparison.Ordinal))
        {
            LastReferenceId = Uri.UnescapeDataString(path["/lari/references/".Length..]);
            ReferenceUploads++;
            return HttpResponses.Json(
                HttpStatusCode.OK,
                $$"""{"name":"lari_ref_{{LastReferenceId}}.png","subfolder":"","type":"input"}""");
        }

        if (request.Method == HttpMethod.Delete && path.StartsWith("/lari/references/", StringComparison.Ordinal))
        {
            LastReferenceId = Uri.UnescapeDataString(path["/lari/references/".Length..]);
            ReferenceDeletes++;
            return HttpResponses.Json(HttpStatusCode.OK, """{"deleted":true,"active":false}""");
        }

        if (request.Method == HttpMethod.Delete && path.StartsWith("/lari/outputs/", StringComparison.Ordinal))
        {
            OutputDeletes.Add(Uri.UnescapeDataString(path["/lari/outputs/".Length..]) + request.RequestUri.Query);
            return FailOutputDelete ? HttpResponses.Status(HttpStatusCode.InternalServerError) : HttpResponses.Json(HttpStatusCode.OK, """{"deleted":1}""");
        }

        if (request.Method == HttpMethod.Get && path == "/queue")
        {
            if (QueueFor is null && ListSubmittedJob && LastPromptId is not null)
            {
                return HttpResponses.Json(
                    HttpStatusCode.OK, $"{{\"queue_running\":[[1,\"{LastPromptId}\",{{}},{{}},[]]],\"queue_pending\":[]}}");
            }

            return HttpResponses.Json(HttpStatusCode.OK, QueueFor is null ? FixtureFile.ReadText(Queue) : QueueFor(LastPromptId ?? string.Empty));
        }

        if (request.Method == HttpMethod.Post && path == "/prompt")
        {
            var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
            lock (_gate)
            {
                LastSubmitBody = body;
                LastPromptId = (string)body["prompt_id"]!;
            }

            return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("submit-ok.json").Replace("__ID__", LastPromptId));
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/history/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(path["/history/".Length..]);
            var call = Interlocked.Increment(ref _historyCalls) - 1;
            var name = History[Math.Min(call, History.Count - 1)];
            return name == "{}"
                ? HttpResponses.Json(HttpStatusCode.OK, "{}")
                : HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText(name).Replace("__ID__", id));
        }

        if (request.Method == HttpMethod.Get && path == "/view")
        {
            return HttpResponses.Bytes(Image, "image/png");
        }

        if (request.Method == HttpMethod.Post && path is "/interrupt" or "/queue")
        {
            return HttpResponses.Json(HttpStatusCode.OK, "{}");
        }

        return HttpResponses.Status(HttpStatusCode.NotFound);
    }
}
