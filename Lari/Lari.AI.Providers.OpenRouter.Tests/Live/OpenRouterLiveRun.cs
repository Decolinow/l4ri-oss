using System.Globalization;
using System.Net;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.AI.Providers.OpenRouter.Pricing;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests.Live;

/// <summary>Step names of the OpenRouter live suite.</summary>
internal static class OpenRouterSteps
{
    public const string Models = "models";
    public const string Completion = "completion";
    public const string Streaming = "streaming";
    public const string Tools = "tools";
    public const string Embeddings = "embeddings";
    public const string Errors = "errors";

    public static readonly string[] All = [Models, Completion, Streaming, Tools, Embeddings, Errors];

    /// <summary>Steps that consume no tokens: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Models, Errors];
}

/// <summary>
/// The configuration and shared state of one run of the OpenRouter live suite: the suite (gate, cost guard, redaction)
/// and, in the dry run, the fake upstream. In the dry run every client is built over the fake handler on a <c>.invalid</c>
/// host; there is no code path to a real network.
/// </summary>
internal sealed class OpenRouterLiveRun
{
    public const string LiveBaseUrl = OpenRouterOptions.DefaultBaseUrl;
    public const string DryBaseUrl = "https://openrouter.invalid/api/v1";
    public const string DryModel = "fake/dry-run-chat";
    public const string DryEmbedModel = "fake/dry-run-embed";

    private static readonly Lazy<OpenRouterLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private OpenRouterLiveRun(LiveSuite suite, FakeHttpMessageHandler? fake)
    {
        Suite = suite;
        Fake = fake;
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static OpenRouterLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>The fake upstream of the dry run; null in a live run.</summary>
    public FakeHttpMessageHandler? Fake { get; }

    public static OpenRouterLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "openrouter", env, OpenRouterSteps.All, OpenRouterSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["MODEL"] = DryModel, ["EMBED_MODEL"] = DryEmbedModel, ["TOOLS"] = "1" });
        return new OpenRouterLiveRun(suite, suite.DryRun ? CreateFake() : null);
    }

    /// <summary>Starts a scenario: skips the test unless the gate lets it run.</summary>
    public static OpenRouterLiveRun Begin(string step, decimal estimatedCostUsd, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd, required);
        return run;
    }

    public string Model => Suite.Variable("MODEL") ?? throw new InvalidOperationException("LARI_TEST_LIVE_OPENROUTER_MODEL is not set.");

    private OpenRouterOptions Options(string? apiKey) => new()
    {
        ApiKey = apiKey ?? Suite.ApiKey,
        Model = Model,
        EmbedModel = Suite.Variable("EMBED_MODEL") ?? OpenRouterOptions.DefaultEmbedModel,
        BaseUrl = Suite.BaseUrl(LiveBaseUrl, DryBaseUrl),
        TimeoutSeconds = (int)Math.Clamp(Suite.MaxDuration.TotalSeconds + 5, 5, 3600)
    };

    private HttpClient NewHttp() => new(Suite.CreateHandler(() => Fake!)) { Timeout = TimeSpan.FromMinutes(5) };

    public ChatLiveTarget Target() => new()
    {
        Suite = Suite,
        Model = Model,
        CreateChat = key => new OpenRouterChatClient(Options(key), NewHttp()),
        CreateEmbedder = Suite.Variable("EMBED_MODEL") is null
            ? null
            : () => new OpenRouterEmbeddingGenerator(Options(null), NewHttp()),
        CheckPricing = CheckPricingAsync
    };

    /// <summary>The pricing catalog parse check. The provider swallows a failed or unparsable catalog and still returns the free alias, so more than the alias must come back.</summary>
    private async Task<string> CheckPricingAsync(CancellationToken token)
    {
        using var http = NewHttp();
        var provider = new OpenRouterPricingProvider(Options(null), http);
        var all = (await provider.GetAllPricingAsync(token)).ToList();
        var parsed = all.Where(p => !string.Equals(p.ModelName, "openrouter/free", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(parsed.Count > 0,
            "The pricing catalog returned nothing besides the free alias: the live catalog was not fetched or not parsed.");
        var configured = all.FirstOrDefault(p => string.Equals(p.ModelName, Model, StringComparison.OrdinalIgnoreCase));
        return $"pricing_entries={parsed.Count}; configured_model_priced={(configured is null ? "no" : $"yes(in={configured.PricePer1MInput.ToString(CultureInfo.InvariantCulture)}/1M,out={configured.PricePer1MOutput.ToString(CultureInfo.InvariantCulture)}/1M)")}";
    }

    /// <summary>A local stand-in for OpenRouter: the adapter's own assumption of the wire shape (see <see cref="FakeOpenAiCompat"/>).</summary>
    private static FakeHttpMessageHandler CreateFake()
    {
        FakeHttpMessageHandler? handler = null;
        handler = new FakeHttpMessageHandler(request =>
        {
            RecordedRequest recorded;
            lock (handler!.Requests) recorded = handler.Requests[^1];
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Method == HttpMethod.Get && path == "/api/v1/models") return Models();

            if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
                return FakeOpenAiCompat.Error(HttpStatusCode.Unauthorized, "No auth credentials found");
            if (request.Method == HttpMethod.Post && path == "/api/v1/chat/completions")
                return FakeOpenAiCompat.Chat(recorded.Body, DryModel);
            if (request.Method == HttpMethod.Post && path == "/api/v1/embeddings")
                return FakeOpenAiCompat.Embedding(DryEmbedModel);
            return FakeOpenAiCompat.Error(HttpStatusCode.NotFound, "Not Found");
        });
        return handler;
    }

    private static HttpResponseMessage Models()
        => HttpResponses.Json(HttpStatusCode.OK, $$"""
            {"data":[
            {"id":"{{DryModel}}","name":"Dry Run Chat","description":"fake","context_length":8192,"pricing":{"prompt":"0.0000001","completion":"0.0000005"},"supported_parameters":["max_tokens","tools"]},
            {"id":"{{DryEmbedModel}}","name":"Dry Run Embed","context_length":8192,"pricing":{"prompt":"0.00000002","completion":"0"},"supported_parameters":[]}
            ]}
            """);
}
