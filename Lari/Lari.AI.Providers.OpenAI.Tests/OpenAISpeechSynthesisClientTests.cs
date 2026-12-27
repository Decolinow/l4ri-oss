using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Exceptions;
using Lari.AI.Providers.OpenAI.Speech;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

public sealed class OpenAISpeechSynthesisClientTests
{
    private const string Key = "sk-test-secret-key";

    private static OpenAISpeechOptions Options(Action<OpenAISpeechOptions>? configure = null)
    {
        var options = new OpenAISpeechOptions
        {
            ApiKey = Key,
            BaseUrl = "https://api.example.test/v1",
            MaxRetries = 2,
            RetryBaseDelaySeconds = 0
        };
        configure?.Invoke(options);
        return options;
    }

    private static HttpResponseMessage Audio(byte[]? bytes = null, string mediaType = "audio/mpeg")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes ?? [1, 2, 3, 4]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        response.Headers.TryAddWithoutValidation("x-request-id", "req_42");
        return response;
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string body, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (retryAfter is { } delay)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
        }

        return response;
    }

    [Fact]
    public async Task Synthesize_posts_json_with_bearer_key_and_maps_audio()
    {
        var handler = new RecordingHandler((_, _) => Audio());
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var result = await client.SynthesizeAsync(
            new SpeechSynthesisRequest(
                "Ola mundo",
                VoiceProfileId: "nova",
                OutputFormat: "wav",
                Settings: new Dictionary<string, string> { ["speed"] = "1.25", ["instructions"] = "calm" }),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("https://api.example.test/v1/audio/speech", handler.Requests[0].Uri);
        Assert.Equal("Bearer", handler.Requests[0].AuthorizationScheme);
        Assert.Equal(Key, handler.Requests[0].AuthorizationParameter);
        Assert.DoesNotContain(Key, handler.Requests[0].Uri, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("gpt-4o-mini-tts", json.RootElement.GetProperty("model").GetString());
        Assert.Equal("Ola mundo", json.RootElement.GetProperty("input").GetString());
        Assert.Equal("nova", json.RootElement.GetProperty("voice").GetString());
        Assert.Equal("wav", json.RootElement.GetProperty("response_format").GetString());
        Assert.Equal(1.25, json.RootElement.GetProperty("speed").GetDouble());
        Assert.Equal("calm", json.RootElement.GetProperty("instructions").GetString());

        Assert.Equal(string.Empty, result.StorageKey);
        Assert.Equal("audio/mpeg", result.ContentType);
        Assert.Equal("openai-speech", result.ProviderName);
        Assert.Equal("gpt-4o-mini-tts", result.ModelId);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, result.Content);
        Assert.Equal("req_42", result.ProviderRequestId);
        Assert.Null(result.Usage);
    }

    [Fact]
    public async Task Synthesize_reads_the_duration_of_pcm_at_24_khz_and_leaves_an_unmeasurable_format_empty()
    {
        var pcmClient = new OpenAISpeechSynthesisClient(
            Options(), new HttpClient(new RecordingHandler((_, _) => Audio(new byte[96000], "audio/L16"))));
        var opusClient = new OpenAISpeechSynthesisClient(
            Options(), new HttpClient(new RecordingHandler((_, _) => Audio(new byte[96000], "audio/ogg"))));

        var pcm = await pcmClient.SynthesizeAsync(new SpeechSynthesisRequest("a", OutputFormat: "pcm"), TestContext.Current.CancellationToken);
        var junk = await opusClient.SynthesizeAsync(new SpeechSynthesisRequest("a", OutputFormat: "opus"), TestContext.Current.CancellationToken);

        Assert.Equal(2, pcm.DurationSeconds);
        Assert.Null(junk.DurationSeconds);
    }

    [Fact]
    public async Task Synthesize_uses_module_defaults_and_request_model_override()
    {
        var handler = new RecordingHandler((_, _) => Audio());
        var client = new OpenAISpeechSynthesisClient(
            Options(o => { o.Model = "tts-1"; o.DefaultVoiceId = "echo"; o.ResponseFormat = "opus"; }),
            new HttpClient(handler));

        await client.SynthesizeAsync(new SpeechSynthesisRequest("a"), TestContext.Current.CancellationToken);
        await client.SynthesizeAsync(new SpeechSynthesisRequest("b", ModelId: "tts-1-hd"), TestContext.Current.CancellationToken);

        using var first = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("tts-1", first.RootElement.GetProperty("model").GetString());
        Assert.Equal("echo", first.RootElement.GetProperty("voice").GetString());
        Assert.Equal("opus", first.RootElement.GetProperty("response_format").GetString());
        Assert.False(first.RootElement.TryGetProperty("speed", out _));
        using var second = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.Equal("tts-1-hd", second.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task Synthesize_rejects_invalid_input_before_any_request()
    {
        var handler = new RecordingHandler((_, _) => Audio());
        var client = new OpenAISpeechSynthesisClient(Options(o => o.MaxTextCharacters = 5), new HttpClient(handler));
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(new SpeechSynthesisRequest(" "), token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(new SpeechSynthesisRequest("123456"), token));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("ok", OutputFormat: "ogg"), token));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SynthesizeAsync(
                new SpeechSynthesisRequest("ok", Settings: new Dictionary<string, string> { ["speed"] = "9" }), token));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SynthesizeAsync(
                new SpeechSynthesisRequest("ok", Settings: new Dictionary<string, string> { ["speed"] = "fast" }), token));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, OpenAISpeechErrorCategory.InvalidRequest, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, OpenAISpeechErrorCategory.InvalidRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, OpenAISpeechErrorCategory.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, OpenAISpeechErrorCategory.Unauthorized, false)]
    [InlineData(HttpStatusCode.NotFound, OpenAISpeechErrorCategory.NotFound, false)]
    public async Task Permanent_failures_are_mapped_and_not_retried(
        HttpStatusCode status, OpenAISpeechErrorCategory category, bool retryable)
    {
        var handler = new RecordingHandler((_, _) => Error(status, """{"error":{"message":"bad voice","code":"x"}}"""));
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.Equal(category, exception.Category);
        Assert.Equal(retryable, exception.IsRetryable);
        Assert.Equal(status, exception.StatusCode);
        Assert.Contains("bad voice", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Insufficient_quota_is_permanent_even_on_429()
    {
        var handler = new RecordingHandler(
            (_, _) => Error(HttpStatusCode.TooManyRequests, """{"error":{"message":"quota","code":"insufficient_quota"}}"""));
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.Equal(OpenAISpeechErrorCategory.QuotaExhausted, exception.Category);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Rate_limits_are_retried_then_succeed()
    {
        var calls = 0;
        var handler = new RecordingHandler((_, _) => ++calls switch
        {
            1 => Error(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""", TimeSpan.Zero),
            2 => Error(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""", TimeSpan.Zero),
            _ => Audio()
        });
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken);

        Assert.Equal(3, handler.Requests.Count);
        Assert.NotNull(result.Content);
    }

    [Fact]
    public async Task Retries_stop_at_the_limit_and_the_last_failure_is_retryable()
    {
        var handler = new RecordingHandler(
            (_, _) => Error(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""", TimeSpan.Zero));
        var client = new OpenAISpeechSynthesisClient(Options(o => o.MaxRetries = 1), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.Equal(OpenAISpeechErrorCategory.RateLimited, exception.Category);
        Assert.True(exception.IsRetryable);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_5xx_is_an_unknown_outcome_and_the_speech_is_sent_once(HttpStatusCode status)
    {
        var handler = new RecordingHandler((_, _) => Error(status, "down"));
        var client = new OpenAISpeechSynthesisClient(Options(o => o.MaxRetries = 3), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.Equal(OpenAISpeechErrorCategory.Unavailable, exception.Category);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Network_failure_has_unknown_outcome_and_is_not_retried()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException($"connection reset for {Key}"));
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.False(exception.IsRetryable);
        Assert.DoesNotContain(Key, exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Timeout_after_send_has_unknown_outcome_and_is_not_retried()
    {
        var handler = new RecordingHandler((_, token) =>
        {
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            token.ThrowIfCancellationRequested();
            return Audio();
        });
        var client = new OpenAISpeechSynthesisClient(Options(o => o.TimeoutSeconds = 1), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Error_message_never_contains_the_key()
    {
        var handler = new RecordingHandler(
            (_, _) => Error(HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"Incorrect API key provided: " + Key + ".\"}}"));
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<OpenAISpeechException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.DoesNotContain(Key, exception.Message, StringComparison.Ordinal);
        Assert.Contains("[redacted]", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Response_over_the_size_cap_is_refused_by_declared_and_streamed_length()
    {
        var oversized = new byte[2048];
        var declared = new RecordingHandler((_, _) => Audio(oversized));
        var client = new OpenAISpeechSynthesisClient(Options(o => o.MaxResponseBytes = 1024), new HttpClient(declared));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        var streamed = new RecordingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(oversized) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            return response;
        });
        var streamingClient = new OpenAISpeechSynthesisClient(Options(o => o.MaxResponseBytes = 1024), new HttpClient(streamed));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => streamingClient.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Json_or_empty_success_bodies_are_not_treated_as_audio()
    {
        var json = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":"nope"}""", Encoding.UTF8, "application/json")
        });
        var empty = new RecordingHandler((_, _) => Audio([]));
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidDataException>(
            () => new OpenAISpeechSynthesisClient(Options(), new HttpClient(json)).SynthesizeAsync(new SpeechSynthesisRequest("hi"), token));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new OpenAISpeechSynthesisClient(Options(), new HttpClient(empty)).SynthesizeAsync(new SpeechSynthesisRequest("hi"), token));
    }

    [Fact]
    public async Task Content_type_falls_back_to_the_requested_format()
    {
        var handler = new RecordingHandler((_, _) => Audio(mediaType: "application/octet-stream"));
        var client = new OpenAISpeechSynthesisClient(Options(), new HttpClient(handler));

        var result = await client.SynthesizeAsync(
            new SpeechSynthesisRequest("hi", OutputFormat: "flac"), TestContext.Current.CancellationToken);

        Assert.Equal("audio/flac", result.ContentType);
    }

    [Fact]
    public async Task Factory_builds_a_client_from_tenant_config_and_enforces_the_host_allow_list()
    {
        var handler = new RecordingHandler((_, _) => Audio());
        var factory = new OpenAISpeechSynthesisClientFactory(
            new FakeHttpClientFactory(handler),
            Microsoft.Extensions.Options.Options.Create(new OpenAISpeechHostPolicy { AllowedBaseHosts = ["api.openai.com", "example.test"] }));
        Assert.Equal("openai-speech", factory.ModuleName);

        var client = factory.CreateClient(
            "openai-speech",
            new Dictionary<string, string>
            {
                ["ApiKey"] = Key,
                ["BaseUrl"] = "https://tts.example.test/v1",
                ["AllowedBaseHosts"] = "example.test",
                ["Model"] = "custom-tts",
                ["DefaultVoiceId"] = "af_bella"
            });
        await client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken);

        Assert.Equal("https://tts.example.test/v1/audio/speech", handler.Requests[0].Uri);
        using var json = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("custom-tts", json.RootElement.GetProperty("model").GetString());
        Assert.Equal("af_bella", json.RootElement.GetProperty("voice").GetString());

        Assert.Throws<ArgumentException>(() => factory.CreateClient(
            "openai-speech", new Dictionary<string, string> { ["ApiKey"] = Key, ["BaseUrl"] = "https://evil.example.org/v1" }));
        Assert.Throws<ArgumentException>(() => factory.CreateClient(
            "openai-speech",
            new Dictionary<string, string> { ["ApiKey"] = Key, ["BaseUrl"] = "http://api.openai.com/v1" }));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient(
            "openai-speech", new Dictionary<string, string> { ["BaseUrl"] = "https://api.openai.com/v1" }));
    }

    [Fact]
    public void Module_registration_exposes_a_descriptor_with_a_secret_key_and_a_speech_factory()
    {
        var services = new ServiceCollection();
        services.AddOpenAISpeech();
        using var provider = services.BuildServiceProvider();

        var descriptor = provider.GetServices<ModuleDescriptor>().Single(d => d.Name == "openai-speech");
        var apiKey = descriptor.Parameters.Single(p => p.Name == "ApiKey");
        Assert.True(apiKey.IsSecret);
        Assert.True(apiKey.IsRequired);
        Assert.Contains(provider.GetServices<ISpeechSynthesisClientFactory>(), f => f.ModuleName == "openai-speech");
    }

    private sealed record Captured(HttpMethod Method, string Uri, string? AuthorizationScheme, string? AuthorizationParameter, string Body);

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Captured(
                request.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                body));
            return responder(request, cancellationToken);
        }
    }
}
