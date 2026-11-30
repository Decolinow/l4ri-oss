using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Embeddings;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests.Live;

/// <summary>Step names of the Gemini API chat live suite.</summary>
internal static class GeminiChatSteps
{
    public const string Models = "models";
    public const string Completion = "completion";
    public const string Streaming = "streaming";
    public const string Tools = "tools";
    public const string Structured = "structured";
    public const string Embeddings = "embeddings";
    public const string Errors = "errors";

    public static readonly string[] All = [Models, Completion, Streaming, Tools, Structured, Embeddings, Errors];

    /// <summary>Steps that consume no tokens: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Models, Errors];
}

/// <summary>
/// The configuration and shared state of one run of the Gemini API chat live suite (provider <c>gemini-chat</c>, so the
/// variables are <c>LARI_TEST_LIVE_GEMINI_CHAT_*</c>; the media suite keeps <c>LARI_TEST_LIVE_GEMINI_*</c>). The key is
/// read from <c>LARI_TEST_LIVE_GEMINI_CHAT_API_KEY</c> or, when that is unset, from <c>GEMINI_API_KEY</c>. The model
/// defaults to the module default and the embedding model to <c>gemini-embedding-001</c>. In the dry run every client is
/// built over a fake handler on a <c>.invalid</c> host; there is no code path to a real network.
/// </summary>
internal sealed class GeminiChatLiveRun
{
    public const string DryBaseUrl = "https://gemini.invalid";
    public const string DryModel = "dry-run-gemini";
    public const string DryEmbedModel = "dry-run-embed";

    private static readonly Lazy<GeminiChatLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private GeminiChatLiveRun(LiveSuite suite, FakeHttpMessageHandler? fake)
    {
        Suite = suite;
        Fake = fake;
    }

    public static GeminiChatLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>The fake upstream of the dry run; null in a live run.</summary>
    public FakeHttpMessageHandler? Fake { get; }

    public static GeminiChatLiveRun Create(Func<string, string?> env)
    {
        var keyVariable = LiveSuite.VariableName("gemini-chat", "API_KEY");
        var suite = LiveSuite.Create(
            "gemini-chat", name => name == keyVariable ? env(name) ?? env("GEMINI_API_KEY") : env(name),
            GeminiChatSteps.All, GeminiChatSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["MODEL"] = DryModel, ["EMBED_MODEL"] = DryEmbedModel });
        return new GeminiChatLiveRun(suite, suite.DryRun ? CreateFake() : null);
    }

    public static GeminiChatLiveRun Begin(string step, decimal estimatedCostUsd, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd, required);
        return run;
    }

    public string Model => Suite.Variable("MODEL") ?? GeminiOptions.DefaultChatModel;
    public string EmbedModel => Suite.Variable("EMBED_MODEL") ?? GeminiOptions.DefaultEmbeddingModel;

    private GeminiOptions Options(string? apiKey) => new()
    {
        ApiKey = apiKey ?? Suite.ApiKey,
        ChatModel = Model,
        EmbeddingModel = EmbedModel,
        BaseUrl = Suite.BaseUrl(GeminiOptions.DefaultBaseUrl, DryBaseUrl),
        RetryBaseDelaySeconds = 1
    };

    private HttpClient NewHttp() => new(Suite.CreateHandler(() => Fake!)) { Timeout = Timeout.InfiniteTimeSpan };

    public ChatLiveTarget Target() => new()
    {
        Suite = Suite,
        Model = Model,
        CreateChat = key => new GeminiChatClient(Options(key), NewHttp()),
        CreateEmbedder = () => new GeminiEmbeddingGenerator(Options(null), NewHttp()),
        // Not an empty list: the adapter falls back to a static list when the call fails, and records it.
        ListsModelsNote = "list=GET /v1beta/models filtered to generateContent (a failed call falls back to a static list: check that models= is not the static count)"
    };

    /// <summary>Structured output: one answer that must be JSON following a schema.</summary>
    public static Task AnswersWithAJsonSchema(GeminiChatLiveRun run) => LiveXunit.RunAsync(run.Suite, "5b AnswersWithAJsonSchema", ChatLiveScenarios.ChatEstimateUsd, async s =>
    {
        using var chat = run.Target().CreateChat(null);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"]}""");
        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Return the JSON object with answer set to ok.")],
            new ChatOptions { MaxOutputTokens = 128, ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), "reply") },
            s.Token);

        using var parsed = JsonDocument.Parse(response.Text);
        Assert.True(parsed.RootElement.TryGetProperty("answer", out var answer) && answer.ValueKind == JsonValueKind.String, "The answer does not follow the schema.");
        s.Note($"json_chars={response.Text.Length}; finish={response.FinishReason?.Value ?? "unreported"}");
    });

    /// <summary>A local stand-in for the Gemini API: the adapter's own assumption of the wire shape, not a recording.</summary>
    private static FakeHttpMessageHandler CreateFake()
    {
        FakeHttpMessageHandler? handler = null;
        handler = new FakeHttpMessageHandler(request =>
        {
            RecordedRequest recorded;
            lock (handler!.Requests) recorded = handler.Requests[^1];
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (!request.Headers.TryGetValues("x-goog-api-key", out var key) || key.FirstOrDefault() != LiveSuite.FakeKey)
            {
                return Error(HttpStatusCode.BadRequest, "API key not valid. Please pass a valid API key.", "INVALID_ARGUMENT");
            }

            if (request.Method == HttpMethod.Get && path == "/v1beta/models")
            {
                return HttpResponses.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    models = new object[]
                    {
                        new { name = "models/" + DryModel, displayName = "Dry run", inputTokenLimit = 1000, supportedGenerationMethods = new[] { "generateContent" } },
                        new { name = "models/" + DryEmbedModel, displayName = "Dry embed", supportedGenerationMethods = new[] { "embedContent" } }
                    }
                }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith(":embedContent", StringComparison.Ordinal))
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"embedding":{"values":[0.1,0.2,0.3,0.4]},"usageMetadata":{"promptTokenCount":2}}""");
            }

            if (request.Method == HttpMethod.Post && path.Contains(":generateContent", StringComparison.Ordinal))
            {
                return Chat(recorded.Body, stream: false);
            }

            if (request.Method == HttpMethod.Post && path.Contains(":streamGenerateContent", StringComparison.Ordinal))
            {
                return Chat(recorded.Body, stream: true);
            }

            return Error(HttpStatusCode.NotFound, "Not Found", "NOT_FOUND");
        });
        return handler;
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string message, string code)
        => HttpResponses.Json(status, JsonSerializer.Serialize(new { error = new { code = (int)status, message, status = code } }));

    private static HttpResponseMessage Chat(string requestBody, bool stream)
    {
        using var doc = JsonDocument.Parse(requestBody);
        var root = doc.RootElement;
        var hasTools = root.TryGetProperty("tools", out _);
        var hasResult = root.GetProperty("contents").EnumerateArray()
            .Any(c => c.GetProperty("parts").EnumerateArray().Any(p => p.TryGetProperty("functionResponse", out _)));
        var structured = root.TryGetProperty("generationConfig", out var config) && config.TryGetProperty("responseJsonSchema", out _);

        string part;
        if (hasTools && !hasResult)
        {
            part = """{"functionCall":{"name":"get_time","args":{}},"thoughtSignature":"dry-run-signature"}""";
        }
        else
        {
            var text = structured ? """{"answer":"ok"}""" : hasResult ? "It is 12:00 UTC." : "ok";
            part = "{\"text\":" + JsonSerializer.Serialize(text) + "}";
        }

        var body = "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[" + part + "]},\"finishReason\":\"STOP\"}],"
            + "\"usageMetadata\":{\"promptTokenCount\":12,\"candidatesTokenCount\":2,\"totalTokenCount\":14},"
            + "\"modelVersion\":\"" + DryModel + "\",\"responseId\":\"dry-run-1\"}";
        return stream
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: " + body + "\r\n\r\n", Encoding.UTF8, "text/event-stream") }
            : HttpResponses.Json(HttpStatusCode.OK, body);
    }
}
