using System.Globalization;
using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Embeddings;
using Lari.AI.Providers.Pollinations.Media;
using Lari.AI.Providers.Pollinations.Models;
using Lari.AI.Providers.Pollinations.Pricing;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Pollinations.Tests.Live;

/// <summary>Step names of the Pollinations live suite.</summary>
internal static class PollinationsSteps
{
    public const string Models = "models";
    public const string Completion = "completion";
    public const string Streaming = "streaming";
    public const string Tools = "tools";
    public const string Embeddings = "embeddings";
    public const string Errors = "errors";
    public const string Image = "image";
    public const string Speech = "speech";

    public static readonly string[] All = [Models, Completion, Streaming, Tools, Embeddings, Errors, Image, Speech];

    /// <summary>Steps that consume no tokens: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Models, Errors];
}

/// <summary>
/// The configuration and shared state of one run of the Pollinations live suite: the suite (gate, cost guard, redaction)
/// and, in the dry run, the fake upstream. In the dry run every client is built over the fake handler on a <c>.invalid</c>
/// host; there is no code path to a real network, including the image URL download of the image client.
/// </summary>
internal sealed class PollinationsLiveRun
{
    public const string LiveBaseUrl = PollinationsOptions.DefaultBaseUrl;
    public const string DryBaseUrl = "https://pollinations.invalid";
    public const string DryModel = "dry-run-chat";
    public const string DryEmbedModel = "dry-run-embed";
    public const string ImagePrompt = "A plain red circle on a white background";
    public const string SpeechPhrase = "Hello.";

    /// <summary>Estimate of one image (the budget for the suite).</summary>
    public const decimal ImageEstimateUsd = 0.02m;

    /// <summary>Estimate of one short speech synthesis.</summary>
    public const decimal SpeechEstimateUsd = 0.01m;

    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    private static readonly Lazy<PollinationsLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private PollinationsLiveRun(LiveSuite suite, FakeHttpMessageHandler? fake)
    {
        Suite = suite;
        Fake = fake;
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static PollinationsLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>The fake upstream of the dry run; null in a live run.</summary>
    public FakeHttpMessageHandler? Fake { get; }

    public static PollinationsLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "pollinations", env, PollinationsSteps.All, PollinationsSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["MODEL"] = DryModel, ["EMBED_MODEL"] = DryEmbedModel });
        return new PollinationsLiveRun(suite, suite.DryRun ? CreateFake() : null);
    }

    /// <summary>Starts a scenario: skips the test unless the gate lets it run.</summary>
    public static PollinationsLiveRun Begin(string step, decimal estimatedCostUsd, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd, required);
        return run;
    }

    public string Model => Suite.Variable("MODEL") ?? throw new InvalidOperationException("LARI_TEST_LIVE_POLLINATIONS_MODEL is not set.");

    public PollinationsOptions Options(string? apiKey = null) => new()
    {
        ApiKey = apiKey ?? Suite.ApiKey,
        Model = Model,
        EmbedModel = Suite.Variable("EMBED_MODEL") ?? PollinationsOptions.DefaultEmbedModel,
        ImageModel = Suite.Variable("IMAGE_MODEL") ?? PollinationsOptions.DefaultImageModel,
        SpeechModel = Suite.Variable("SPEECH_MODEL") ?? PollinationsOptions.DefaultSpeechModel,
        BaseUrl = Suite.BaseUrl(LiveBaseUrl, DryBaseUrl),
        // The suite makes one attempt per call: a retry would be a second charge and a longer run.
        MaxRetries = 1,
        TextTimeoutSeconds = Timeout(),
        ImageTimeoutSeconds = Timeout(),
        AudioTimeoutSeconds = Timeout()
    };

    private int Timeout() => (int)Math.Clamp(Suite.MaxDuration.TotalSeconds + 5, 5, 3600);

    public HttpClient NewHttp() => new(Suite.CreateHandler(() => Fake!)) { Timeout = TimeSpan.FromMinutes(5) };

    public ChatLiveTarget Target() => new()
    {
        Suite = Suite,
        Model = Model,
        CreateChat = key => new PollinationsChatClient(Options(key), NewHttp()),
        CreateEmbedder = Suite.Variable("EMBED_MODEL") is null
            ? null
            : () => new PollinationsEmbeddingGenerator(Options(), NewHttp()),
        CheckPricing = CheckPricingAsync
    };

    /// <summary>The pricing catalog parse check: the catalog must list models, and the note records how many carry a price and whether the configured one does.</summary>
    private async Task<string> CheckPricingAsync(CancellationToken token)
    {
        using var http = NewHttp();
        using var catalog = new PollinationsModelCatalog(Options(), http);
        var priced = (await new PollinationsPricingProvider(catalog).GetAllPricingAsync(token)).ToList();
        var configured = priced.FirstOrDefault(p => string.Equals(p.ModelName, Model, StringComparison.OrdinalIgnoreCase));
        return $"priced_models={priced.Count}; configured_model_priced={(configured is null ? "no" : $"yes(in={configured.PricePer1MInput.ToString(CultureInfo.InvariantCulture)}/1M)")}";
    }

    /// <summary>The image scenario: one image through <see cref="PollinationsImageGenerationClient"/> at the smallest size the adapter maps (1:1).</summary>
    public async Task GenerateOneSmallImageAsync(LiveScenario s)
    {
        using var http = NewHttp();
        var client = new PollinationsImageGenerationClient(Options(), http);
        var result = await client.GenerateAsync(new ImageGenerationRequest(ImagePrompt, [], AspectRatio: "1:1", Count: 1), s.Token);

        var image = Assert.Single(result.Images);
        Assert.NotEmpty(image.Content);
        Assert.StartsWith("image/", image.ContentType, StringComparison.OrdinalIgnoreCase);
        var format = ImageSignature(image.Content);
        Assert.True(format is not null, "The image bytes do not start with a PNG, JPEG or WebP signature.");
        s.Note($"image_bytes={image.Content.Length}; content_type={image.ContentType}; signature={format}; model={result.ModelId}");
    }

    /// <summary>The speech scenario: one short phrase through <see cref="PollinationsSpeechSynthesisClient"/>.</summary>
    public async Task SynthesizeOnePhraseAsync(LiveScenario s)
    {
        using var http = NewHttp();
        var client = new PollinationsSpeechSynthesisClient(Options(), http);
        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest(SpeechPhrase), s.Token);

        Assert.NotNull(result.Content);
        Assert.NotEmpty(result.Content);
        Assert.StartsWith("audio/", result.ContentType, StringComparison.OrdinalIgnoreCase);
        s.Note($"audio_bytes={result.Content.Length}; content_type={result.ContentType}; model={result.ModelId}");
    }

    internal static string? ImageSignature(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "jpeg";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return "webp";
        return null;
    }

    /// <summary>A local stand-in for Pollinations: the adapter's own assumption of the wire shape (see <see cref="FakeOpenAiCompat"/>).</summary>
    private static FakeHttpMessageHandler CreateFake()
    {
        FakeHttpMessageHandler? handler = null;
        handler = new FakeHttpMessageHandler(request =>
        {
            RecordedRequest recorded;
            lock (handler!.Requests) recorded = handler.Requests[^1];
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
                return FakeOpenAiCompat.Error(HttpStatusCode.Unauthorized, "Invalid API key");
            if (request.Method == HttpMethod.Get && path == "/v1/models")
                return HttpResponses.Json(HttpStatusCode.OK, $$"""
                    {"data":[
                    {"id":"{{DryModel}}","name":"Dry Run Chat","input_modalities":["text"],"output_modalities":["text"],"supported_endpoints":["/v1/chat/completions"],"pricing":{"prompt":0.1,"completion":0.5} },
                    {"id":"{{DryEmbedModel}}","name":"Dry Run Embed","supported_endpoints":["/v1/embeddings"],"pricing":{"prompt":0.02} }
                    ]}
                    """);
            if (request.Method == HttpMethod.Get)
                return FakeOpenAiCompat.Error(HttpStatusCode.NotFound, "Not Found");
            if (request.Method == HttpMethod.Post && path == "/v1/chat/completions")
                return FakeOpenAiCompat.Chat(recorded.Body, DryModel);
            if (request.Method == HttpMethod.Post && path == "/v1/embeddings")
                return FakeOpenAiCompat.Embedding(DryEmbedModel);
            if (request.Method == HttpMethod.Post && path == "/v1/images/generations")
                return HttpResponses.Json(HttpStatusCode.OK, "{\"data\":[{\"b64_json\":\"" + TinyPngBase64 + "\",\"output_format\":\"png\"}]}");
            if (request.Method == HttpMethod.Post && path == "/v1/audio/speech")
                return HttpResponses.Bytes([0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x21], "audio/mpeg");
            return FakeOpenAiCompat.Error(HttpStatusCode.NotFound, "Not Found");
        });
        return handler;
    }
}
