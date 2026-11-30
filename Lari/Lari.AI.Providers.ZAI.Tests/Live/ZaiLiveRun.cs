using System.Net;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Embeddings;
using Lari.AI.Providers.ZAI.Pricing;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Live;

/// <summary>Step names of the Z.AI live suite.</summary>
internal static class ZaiSteps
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
/// The configuration and shared state of one run of the Z.AI live suite: the suite (gate, cost guard, redaction) and, in
/// the dry run, the fake upstream. In the dry run every client is built over the fake handler on a <c>.invalid</c> host;
/// there is no code path to a real network.
/// </summary>
internal sealed class ZaiLiveRun
{
    public const string LiveBaseUrl = ZAIOptions.DefaultBaseUrl;
    public const string DryBaseUrl = "https://zai.invalid/api/paas/v4";
    public const string DryModel = "dry-run-chat";
    public const string DryEmbedModel = "dry-run-embed";

    private static readonly Lazy<ZaiLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private ZaiLiveRun(LiveSuite suite, FakeHttpMessageHandler? fake)
    {
        Suite = suite;
        Fake = fake;
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static ZaiLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>The fake upstream of the dry run; null in a live run.</summary>
    public FakeHttpMessageHandler? Fake { get; }

    public static ZaiLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "zai", env, ZaiSteps.All, ZaiSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["MODEL"] = DryModel, ["EMBED_MODEL"] = DryEmbedModel, ["TOOLS"] = "1" });
        return new ZaiLiveRun(suite, suite.DryRun ? CreateFake() : null);
    }

    /// <summary>Starts a scenario: skips the test unless the gate lets it run.</summary>
    public static ZaiLiveRun Begin(string step, decimal estimatedCostUsd, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd, required);
        return run;
    }

    public string Model => Suite.Variable("MODEL") ?? throw new InvalidOperationException("LARI_TEST_LIVE_ZAI_MODEL is not set.");

    private ZAIOptions Options(string? apiKey) => new()
    {
        ApiKey = apiKey ?? Suite.ApiKey,
        Model = Model,
        EmbeddingModel = Suite.Variable("EMBED_MODEL") ?? string.Empty,
        BaseUrl = Suite.BaseUrl(LiveBaseUrl, DryBaseUrl)
    };

    private HttpClient NewHttp() => new(Suite.CreateHandler(() => Fake!)) { Timeout = TimeSpan.FromMinutes(5) };

    public ChatLiveTarget Target() => new()
    {
        Suite = Suite,
        Model = Model,
        CreateChat = key => new ZAIChatClient(Options(key), NewHttp()),
        CreateEmbedder = Suite.Variable("EMBED_MODEL") is null
            ? null
            : () => new ZAIEmbeddingGenerator(Options(null), NewHttp()),
        ListsModelsNote = "list=static (the adapter returns the single configured model and makes no request, so this step proves nothing about the Z.AI catalog)",
        CheckPricing = CheckPricingAsync
    };

    /// <summary>Z.AI publishes no prices through its API: the adapter seeds them. Records whether the configured model has a seeded price; an unpriced model is a finding, not a failure.</summary>
    private async Task<string> CheckPricingAsync(CancellationToken token)
    {
        var provider = new ZAIPricingProvider(Options(null));
        var all = (await provider.GetAllPricingAsync(token)).ToList();
        Assert.NotEmpty(all);
        var configured = await provider.GetPricingAsync(Model, token);
        return $"pricing_seed_entries={all.Count}; configured_model_priced={(configured is null ? "no (unpriced: record it)" : "yes")}";
    }

    /// <summary>A local stand-in for Z.AI: the adapter's own assumption of the wire shape (see <see cref="FakeOpenAiCompat"/>).</summary>
    private static FakeHttpMessageHandler CreateFake()
    {
        FakeHttpMessageHandler? handler = null;
        handler = new FakeHttpMessageHandler(request =>
        {
            RecordedRequest recorded;
            lock (handler!.Requests) recorded = handler.Requests[^1];
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
                return FakeOpenAiCompat.Error(HttpStatusCode.Unauthorized, "token expired or incorrect");
            if (request.Method == HttpMethod.Post && path == "/api/paas/v4/chat/completions")
                return FakeOpenAiCompat.Chat(recorded.Body, DryModel);
            if (request.Method == HttpMethod.Post && path == "/api/paas/v4/embeddings")
                return FakeOpenAiCompat.Embedding(DryEmbedModel);
            return FakeOpenAiCompat.Error(HttpStatusCode.NotFound, "Not Found");
        });
        return handler;
    }
}
