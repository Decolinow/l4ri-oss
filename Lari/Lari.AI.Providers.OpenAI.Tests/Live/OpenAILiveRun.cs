using System.Globalization;
using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Exceptions;
using Lari.AI.Providers.OpenAI.Image;
using Lari.AI.Providers.OpenAI.Speech;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests.Live;

/// <summary>Step names of the OpenAI live suite.</summary>
internal static class OpenAISteps
{
    public const string Speech = "speech";
    public const string Image = "image";
    public const string Errors = "errors";

    public static readonly string[] All = [Speech, Image, Errors];

    /// <summary>Steps that cost nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Errors];
}

/// <summary>
/// The configuration and shared state of one run of the OpenAI live suite (image generation and speech; the OpenAI package
/// has no chat client). In the dry run every client is built over a fake handler on a <c>.invalid</c> host; there is no code
/// path to a real network.
/// </summary>
internal sealed class OpenAILiveRun
{
    public const string DryBaseUrl = "https://openai.invalid/v1";
    public const string BadKey = "invalid-key-not-real";
    public const string SpeechPhrase = "Hello.";
    public const string ImagePrompt = "A plain red circle on a white background";

    /// <summary>Estimate of one short speech synthesis.</summary>
    public const decimal SpeechEstimateUsd = 0.01m;

    /// <summary>Default estimate of one small, low-quality image, overridable with <c>LARI_TEST_LIVE_OPENAI_IMAGE_COST_USD</c>.</summary>
    public const decimal DefaultImageEstimateUsd = 0.05m;

    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    private static readonly Lazy<OpenAILiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private OpenAILiveRun(LiveSuite suite, FakeHttpMessageHandler? fake)
    {
        Suite = suite;
        Fake = fake;
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static OpenAILiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>The fake upstream of the dry run; null in a live run.</summary>
    public FakeHttpMessageHandler? Fake { get; }

    public static OpenAILiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "openai", env, OpenAISteps.All, OpenAISteps.Free,
            dryDefaults: new Dictionary<string, string> { ["SPEECH_MODEL"] = "dry-run-tts", ["IMAGE_MODEL"] = "dry-run-image" });
        return new OpenAILiveRun(suite, suite.DryRun ? CreateFake() : null);
    }

    /// <summary>The declared cost of one image: the variable, or the default when it is unset or not a decimal number.</summary>
    public decimal ImageEstimateUsd
        => decimal.TryParse(Suite.Variable("IMAGE_COST_USD"), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) && cost >= 0
            ? cost
            : DefaultImageEstimateUsd;

    /// <summary>Starts a scenario: skips the test unless the gate lets it run.</summary>
    public static OpenAILiveRun Begin(string step, decimal? estimatedCostUsd, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd ?? run.ImageEstimateUsd, required);
        return run;
    }

    private string BaseUrl => Suite.BaseUrl(OpenAIOptions.DefaultBaseUrl, DryBaseUrl);

    private int TimeoutSeconds => (int)Math.Clamp(Suite.MaxDuration.TotalSeconds + 5, 5, 3600);

    private HttpClient NewHttp() => new(Suite.CreateHandler(() => Fake!)) { Timeout = TimeSpan.FromMinutes(5) };

    private OpenAISpeechSynthesisClient SpeechClient(string? apiKey = null) => new(
        new OpenAISpeechOptions
        {
            ApiKey = apiKey ?? Suite.ApiKey,
            BaseUrl = BaseUrl,
            Model = Suite.Variable("SPEECH_MODEL") ?? OpenAISpeechOptions.DefaultModel,
            // One attempt per call: a retry would be a second charge, and the suite wants the raw behavior.
            MaxRetries = 0,
            TimeoutSeconds = TimeoutSeconds
        },
        NewHttp());

    /// <summary>The speech scenario: one short phrase with the cheapest model the owner chose.</summary>
    public async Task SynthesizeOnePhraseAsync(LiveScenario s)
    {
        var result = await SpeechClient().SynthesizeAsync(new SpeechSynthesisRequest(SpeechPhrase), s.Token);

        Assert.NotNull(result.Content);
        Assert.NotEmpty(result.Content);
        Assert.StartsWith("audio/", result.ContentType, StringComparison.OrdinalIgnoreCase);
        s.Note($"audio_bytes={result.Content.Length}; content_type={result.ContentType}; model={result.ModelId}; usage_reported={result.Usage is not null}");
    }

    /// <summary>The image scenario: one image at the smallest size the adapter maps (1:1) and the lowest quality, with the model the owner chose.</summary>
    public async Task GenerateOneSmallImageAsync(LiveScenario s)
    {
        using var http = NewHttp();
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions
            {
                ApiKey = Suite.ApiKey,
                BaseUrl = BaseUrl,
                ImageModel = Suite.Variable("IMAGE_MODEL") ?? OpenAIOptions.DefaultImageModel,
                TimeoutSeconds = TimeoutSeconds
            },
            http);
        var result = await client.GenerateAsync(new ImageGenerationRequest(ImagePrompt, [], AspectRatio: "1:1", Count: 1, Quality: "low"), s.Token);

        var image = Assert.Single(result.Images);
        Assert.NotEmpty(image.Content);
        var format = ImageSignature(image.Content);
        Assert.True(format is not null, "The image bytes do not start with a PNG, JPEG or WebP signature.");
        var usage = image.Usage is null ? "not reported" : $"in={image.Usage.InputTokens},out={image.Usage.OutputTokens}";
        s.Note($"image_bytes={image.Content.Length}; content_type={image.ContentType}; signature={format}; model={result.ModelId}; usage={usage}");
    }

    /// <summary>A bad key must be refused before anything is generated, with a message that does not carry the key.</summary>
    public async Task RejectsABadKeyAsync(LiveScenario s)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => SpeechClient(BadKey).SynthesizeAsync(new SpeechSynthesisRequest(SpeechPhrase), s.Token));

        var speech = Assert.IsType<OpenAISpeechException>(error);
        Assert.Equal(OpenAISpeechErrorCategory.Unauthorized, speech.Category);
        Assert.DoesNotContain(BadKey, speech.Message, StringComparison.Ordinal);
        s.Note($"category={speech.Category}; key_not_in_message=true");
    }

    internal static string? ImageSignature(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "jpeg";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return "webp";
        return null;
    }

    /// <summary>A local stand-in for OpenAI: the adapter's own assumption of the wire shape (taken from its fake-handler tests), not a recording of the service.</summary>
    private static FakeHttpMessageHandler CreateFake()
        => new(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
                return HttpResponses.Json(HttpStatusCode.Unauthorized,
                    """{"error":{"message":"Incorrect API key provided.","type":"invalid_request_error","code":"invalid_api_key"}}""");
            if (request.Method == HttpMethod.Post && path == "/v1/audio/speech")
                return HttpResponses.Bytes([0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x21], "audio/mpeg");
            if (request.Method == HttpMethod.Post && path == "/v1/images/generations")
                return HttpResponses.Json(HttpStatusCode.OK,
                    "{\"data\":[{\"b64_json\":\"" + TinyPngBase64 + "\"}],\"usage\":{\"input_tokens\":12,\"output_tokens\":272,\"total_tokens\":284}}");
            return HttpResponses.Json(HttpStatusCode.NotFound, """{"error":{"message":"Not Found"}}""");
        });
}
