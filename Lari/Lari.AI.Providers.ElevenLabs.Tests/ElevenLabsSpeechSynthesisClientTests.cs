using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using System.Net;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Exceptions;
using Lari.AI.Providers.ElevenLabs.Speech;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests;

public sealed class ElevenLabsSpeechSynthesisClientTests
{
    private static HttpResponseMessage Audio()
    {
        var response = HttpResponses.Bytes(FixtureFile.ReadBytes("tts-success.mp3"), "audio/mpeg");
        response.Headers.Add("request-id", "req-1");
        return response;
    }

    internal static ElevenLabsOptions Options(Action<ElevenLabsOptions>? configure = null)
    {
        var options = new ElevenLabsOptions
        {
            ApiKey = "secret",
            BaseUrl = "https://eleven.test",
            DefaultVoiceId = "voice-default",
            RetryBaseDelaySeconds = 0
        };
        configure?.Invoke(options);
        return options;
    }

    private static ElevenLabsSpeechSynthesisClient Client(FakeHttpMessageHandler handler, ElevenLabsOptions? options = null)
        => new(options ?? Options(), new HttpClient(handler));

    private static JsonElement Body(FakeHttpMessageHandler handler)
        => JsonDocument.Parse(handler.Requests[0].Body).RootElement.Clone();

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task SynthesizeAsync_SendsEnableLoggingFalseOnlyForZeroRetention(bool option, bool? requested, bool sent)
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());

        await Client(handler, Options(o => o.ZeroRetention = option)).SynthesizeAsync(
            new SpeechSynthesisRequest("Hello there", ZeroRetention: requested), TestContext.Current.CancellationToken);

        Assert.Equal(sent, handler.Requests[0].Uri!.Query.Contains("enable_logging=false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SynthesizeAsync_SaysZeroRetentionWasRefusedWithoutRepeating()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => Client(handler, Options(o => o.ZeroRetention = true))
            .SynthesizeAsync(new SpeechSynthesisRequest("Hello there"), TestContext.Current.CancellationToken));

        Assert.Contains("zero-retention", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SynthesizeAsync_ReadsTheDurationOfRawPcmFromTheRateInTheOutputFormat()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[64000], "application/octet-stream"));

        var result = await Client(handler).SynthesizeAsync(
            new SpeechSynthesisRequest("Hello there", OutputFormat: "pcm_16000"), TestContext.Current.CancellationToken);

        Assert.Equal(2, result.DurationSeconds);
    }

    [Fact]
    public async Task SynthesizeAsync_LeavesTheDurationEmptyForAFormatItCannotMeasure()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[64000], "audio/ogg"));

        var result = await Client(handler).SynthesizeAsync(
            new SpeechSynthesisRequest("Hello there", OutputFormat: "opus_48000_64"), TestContext.Current.CancellationToken);

        Assert.Null(result.DurationSeconds);
    }

    [Fact]
    public async Task SynthesizeAsync_ReportsCharacterCostFromTheResponseHeader()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = Audio();
            response.Headers.Add("character-cost", "11");
            return response;
        });

        var result = await Client(handler).SynthesizeAsync(new SpeechSynthesisRequest("Hello there"), TestContext.Current.CancellationToken);

        Assert.Equal(11, result.Usage?.Characters);
    }

    [Fact]
    public async Task SynthesizeAsync_LeavesUsageNullWithoutTheCostHeader()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());

        var result = await Client(handler).SynthesizeAsync(new SpeechSynthesisRequest("Hello there"), TestContext.Current.CancellationToken);

        Assert.Null(result.Usage);
    }

    [Fact]
    public async Task SynthesizeAsync_PostsToTheVoiceWithTheApiKeyHeader()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler);

        await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello there", VoiceProfileId: "voice 1"), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v1/text-to-speech/voice%201", request.Uri!.AbsolutePath);
        Assert.Equal("?output_format=mp3_44100_128", request.Uri.Query);
        Assert.Equal("secret", request.Header("xi-api-key"));
        Assert.Null(request.Header("Authorization"));
        Assert.DoesNotContain("secret", request.Uri.ToString());
    }

    [Fact]
    public async Task SynthesizeAsync_SendsModelVoiceSettingsAndNormalization()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler);

        await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello there"), TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.Equal("Hello there", body.GetProperty("text").GetString());
        Assert.Equal("eleven_flash_v2_5", body.GetProperty("model_id").GetString());
        var settings = body.GetProperty("voice_settings");
        Assert.Equal(0.55, settings.GetProperty("stability").GetDouble());
        Assert.Equal(0.75, settings.GetProperty("similarity_boost").GetDouble());
        Assert.Equal(0.0, settings.GetProperty("style").GetDouble());
        Assert.Equal(1.0, settings.GetProperty("speed").GetDouble());
        Assert.True(settings.GetProperty("use_speaker_boost").GetBoolean());
        Assert.Equal("auto", body.GetProperty("apply_text_normalization").GetString());
        Assert.Equal("/v1/text-to-speech/voice-default", handler.Requests[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task SynthesizeAsync_ReturnsTheAudioBytes()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler);

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello there"), TestContext.Current.CancellationToken);

        Assert.Equal(FixtureFile.ReadBytes("tts-success.mp3"), result.Content);
        Assert.Equal("", result.StorageKey);
        Assert.Equal("elevenlabs", result.ProviderName);
        Assert.Equal("audio/mpeg", result.ContentType);
        Assert.Equal("req-1", result.ProviderRequestId);
        Assert.Equal("eleven_flash_v2_5", result.ModelId);
    }

    [Fact]
    public async Task SynthesizeAsync_RequestSettingsOverrideModuleDefaults()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler);
        var request = new SpeechSynthesisRequest(
            "Hello there",
            ModelId: "eleven_flash_v2_5",
            OutputFormat: "mp3_22050_32",
            Settings: new Dictionary<string, string>
            {
                ["stability"] = "0.2",
                ["similarity_boost"] = "0.9",
                ["style"] = "0.4",
                ["speed"] = "1.1"
            });

        await client.SynthesizeAsync(request, TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.Equal("eleven_flash_v2_5", body.GetProperty("model_id").GetString());
        var settings = body.GetProperty("voice_settings");
        Assert.Equal(0.2, settings.GetProperty("stability").GetDouble());
        Assert.Equal(0.9, settings.GetProperty("similarity_boost").GetDouble());
        Assert.Equal(0.4, settings.GetProperty("style").GetDouble());
        Assert.Equal(1.1, settings.GetProperty("speed").GetDouble());
        Assert.Equal("?output_format=mp3_22050_32", handler.Requests[0].Uri!.Query);
    }

    [Fact]
    public async Task SynthesizeAsync_SendsLanguageCodeOnlyForModelsThatSupportIt()
    {
        var supporting = new FakeHttpMessageHandler(_ => Audio());
        await Client(supporting).SynthesizeAsync(
            new SpeechSynthesisRequest("Hello", ModelId: "eleven_flash_v2_5", LanguageCode: "pt"),
            TestContext.Current.CancellationToken);
        var other = new FakeHttpMessageHandler(_ => Audio());
        await Client(other).SynthesizeAsync(
            new SpeechSynthesisRequest("Hello", ModelId: "eleven_multilingual_v2", LanguageCode: "pt"),
            TestContext.Current.CancellationToken);

        Assert.Equal("pt", Body(supporting).GetProperty("language_code").GetString());
        Assert.False(Body(other).TryGetProperty("language_code", out _));
    }

    [Fact]
    public async Task SynthesizeAsync_WithoutAnyVoice_ThrowsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler, Options(o => o.DefaultVoiceId = ""));

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SynthesizeAsync_WithTextOverTheLimit_ThrowsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler, Options(o => o.MaxTextCharacters = 10));

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("this text is longer than ten characters"), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SynthesizeAsync_WithBlankText_ThrowsBeforeAnyRequest(string text)
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest(text), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("stability", "1.5")]
    [InlineData("similarity_boost", "-0.1")]
    [InlineData("style", "2")]
    [InlineData("speed", "0.5")]
    [InlineData("speed", "1.3")]
    [InlineData("stability", "not-a-number")]
    public async Task SynthesizeAsync_WithASettingOutOfRange_ThrowsBeforeAnyRequest(string key, string value)
    {
        var handler = new FakeHttpMessageHandler(_ => Audio());
        var client = Client(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello", Settings: new Dictionary<string, string> { [key] = value }),
            TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SynthesizeAsync_WithAResponseSmallerThanOneKilobyte_Throws()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[100], "audio/mpeg"));
        var client = Client(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SynthesizeAsync_DoesNotParseTheSuccessResponseAsJson()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[2048], "application/octet-stream"));
        var client = Client(handler);

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken);

        Assert.Equal(2048, result.Content!.Length);
    }
    private static HttpResponseMessage Json(HttpStatusCode status, string fixture)
        => HttpResponses.Json(status, FixtureFile.ReadText(fixture));

    [Fact]
    public async Task A422IsPermanentAndCarriesTheValidationMessage()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.UnprocessableEntity, "tts-422.json"));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.InvalidRequest, exception.Category);
        Assert.Contains("Text is too long for the selected model", exception.Message);
        Assert.False(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A401And403ArePermanent(HttpStatusCode status)
    {
        var handler = new FakeHttpMessageHandler(_ => Json(status, "tts-401.json"));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.Unauthorized, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A404NamesTheVoice()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NotFound));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello", VoiceProfileId: "voice-missing"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.NotFound, exception.Category);
        Assert.Contains("voice-missing", exception.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A429IsRetriedAfterRetryAfter()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero)
            : Audio());
        var client = Client(handler);

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken);

        Assert.NotNull(result.Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A500OnTheSpeechPostMakesExactlyOneRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.InternalServerError));
        var client = Client(handler, Options(o => o.MaxRetries = 3));

        await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A5xxOnTheSpeechCallIsNotRepeatedBecauseItMayAlreadyBeBilled()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable));
        var client = Client(handler, Options(o => o.MaxRetries = 2));

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.Unavailable, exception.Category);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARetryAfterAboveTheCapFailsAtOnceWithoutWaiting()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromHours(1)));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.RateLimited, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARetryAfterAboveTheConfiguredCapFailsAtOnce()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(10)));
        var client = Client(handler, Options(o => o.MaxRetryAfterSeconds = 5));

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.RateLimited, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A409IsRetriedOnlyUpToMaxRetries()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.Conflict));
        var client = Client(handler, Options(o => o.MaxRetries = 1));

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Equal(ElevenLabsErrorCategory.RateLimited, exception.Category);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ATimeoutAfterTheRequestWasSentIsNotRetried()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new TaskCanceledException("timed out"));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ACancellationByTheCallerIsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHttpMessageHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException("cancelled");
        });
        var client = Client(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), cts.Token));
    }

    [Fact]
    public async Task TheApiKeyNeverAppearsInAnExceptionMessage()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.Unauthorized, "tts-401.json"));
        var client = Client(handler, Options(o => o.ApiKey = "sk-very-secret-key"));

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.DoesNotContain("sk-very-secret-key", exception.Message);
        Assert.DoesNotContain("sk-very-secret-key", exception.ToString());
    }

    [Fact]
    public async Task AnErrorBodyIsBoundedInTheMessage()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest, new string('x', 5000)));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<ElevenLabsException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.True(exception.Message.Length < 800);
    }
    [Fact]
    public async Task SynthesizeAsync_WhenTheAudioExceedsTheCap_Throws()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[4096]))
        });
        var client = Client(handler, Options(o => o.MaxResponseBytes = 2048));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Contains("maximum", exception.Message);
    }

    [Fact]
    public async Task SynthesizeAsync_WithADeclaredLengthOverTheCap_ThrowsWithoutReadingTheBody()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = HttpResponses.Bytes(new byte[4096], "audio/mpeg");
            return response;
        });
        var client = Client(handler, Options(o => o.MaxResponseBytes = 2048));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.SynthesizeAsync(
            new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));

        Assert.Contains("maximum", exception.Message);
    }
}
