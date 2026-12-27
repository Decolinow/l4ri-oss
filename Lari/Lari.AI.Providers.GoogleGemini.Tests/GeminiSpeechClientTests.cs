using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

/// <summary>
/// Gemini speech through the Interactions API, exactly as https://aistudio.google.com/docs/speech-generation documents it
/// (read 2026-12-02; generateContent is not documented there and is not implemented). No test touches the network.
/// </summary>
public sealed class GeminiSpeechClientTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Half a second of a 24 kHz mono 16-bit ramp.</summary>
    private static readonly byte[] Pcm = Enumerable.Range(0, 24_000).SelectMany(i => BitConverter.GetBytes((short)(i % 200))).ToArray();

    private static string Answer(byte[] audio, string? mime = null, string id = "v1_tts_0001", string status = "completed")
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["status"] = status,
            ["steps"] = new object[]
            {
                new { type = "user_input", content = new object[] { new { type = "text", text = "x" } } },
                new
                {
                    type = "model_output",
                    content = new object[] { new Dictionary<string, object?> { ["type"] = "audio", ["data"] = Convert.ToBase64String(audio), ["mime_type"] = mime } }
                }
            },
            ["usage"] = new { total_input_tokens = 40, total_output_tokens = 75, total_tokens = 115 }
        });

    private static Func<HttpRequestMessage, HttpResponseMessage> Ok(string json) => _ => HttpResponses.Json(HttpStatusCode.OK, json);

    private static GeminiSpeechClient Client(FakeHttpMessageHandler handler, GeminiOptions? options = null)
        => new(options ?? Options(), new HttpClient(handler));

    private static SpeechSynthesisRequest Request(string text = "Ola, mundo.", string? voice = null, string? format = null, IReadOnlyDictionary<string, string>? settings = null)
        => new(text, voice, OutputFormat: format, LanguageCode: "pt-BR", Settings: settings);

    [Fact]
    public async Task SendsTheDocumentedInteractionsRequest()
    {
        var handler = Script(Ok(Answer(Pcm)));
        var settings = new Dictionary<string, string> { ["style"] = "calmo e acolhedor" };

        await Client(handler).SynthesizeAsync(Request("Ola, mundo.", "Puck", settings: settings), Token);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal($"https://{ApiHost}{InteractionsPath}", sent.Uri!.ToString());
        Assert.Equal(ApiKey, sent.Header("x-goog-api-key"));
        Assert.DoesNotContain(ApiKey, sent.Uri.ToString());
        Assert.Null(sent.Header("Api-Revision"));
        using var body = Body(sent);
        var root = body.RootElement;
        Assert.Equal("gemini-3.8-flash-tts", root.GetProperty("model").GetString());
        var turn = root.GetProperty("input")[0];
        Assert.Equal("user_input", turn.GetProperty("type").GetString());
        var content = turn.GetProperty("content")[0];
        Assert.Equal("text", content.GetProperty("type").GetString());
        Assert.Equal("Ola, mundo.", content.GetProperty("text").GetString());
        var annotation = content.GetProperty("annotations")[0];
        Assert.Equal("speech_metadata", annotation.GetProperty("type").GetString());
        Assert.Equal("calmo e acolhedor", annotation.GetProperty("style").GetString());
        var format = root.GetProperty("response_format");
        Assert.Equal("audio", format.GetProperty("type").GetString());
        Assert.Equal("audio/l16", format.GetProperty("mime_type").GetString());
        Assert.Equal(24000, format.GetProperty("sample_rate").GetInt32());
        Assert.Equal("Puck", root.GetProperty("generation_config").GetProperty("speech_config")[0].GetProperty("voice").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.DoesNotContain("pt-BR", sent.Body);
    }

    [Fact]
    public async Task WithoutVoiceOrStyleUsesTheModuleDefaultsAndSendsNoAnnotation()
    {
        var handler = Script(Ok(Answer(Pcm)));
        var options = Options(o => { o.SpeechVoice = "Charon"; o.SpeechModel = "gemini-3.8-flash-lite-tts"; });

        await Client(handler, options).SynthesizeAsync(Request(), Token);

        using var body = Body(Assert.Single(handler.Requests));
        Assert.Equal("gemini-3.8-flash-lite-tts", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("Charon", body.RootElement.GetProperty("generation_config").GetProperty("speech_config")[0].GetProperty("voice").GetString());
        Assert.False(body.RootElement.GetProperty("input")[0].GetProperty("content")[0].TryGetProperty("annotations", out _));
    }

    [Fact]
    public async Task ARequestModelOverridesTheModuleModel()
    {
        var handler = Script(Ok(Answer(Pcm)));

        var result = await Client(handler).SynthesizeAsync(Request() with { ModelId = "gemini-3.1-flash-tts-preview" }, Token);

        using var body = Body(Assert.Single(handler.Requests));
        Assert.Equal("gemini-3.1-flash-tts-preview", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("gemini-3.1-flash-tts-preview", result.ModelId);
    }

    [Fact]
    public async Task RawPcmIsWrappedInAWavHeaderAt24kHz()
    {
        var result = await Client(Script(Ok(Answer(Pcm)))).SynthesizeAsync(Request(), Token);

        Assert.Equal("audio/wav", result.ContentType);
        Assert.Equal(string.Empty, result.StorageKey);
        var wav = result.Content!;
        Assert.Equal(44 + Pcm.Length, wav.Length);
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal("WAVE"u8.ToArray(), wav[8..12]);
        Assert.Equal(36 + Pcm.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal(24000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(48000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(28)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal(Pcm.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(Pcm, wav[44..]);
    }

    [Fact]
    public async Task ResultCarriesRequestIdDurationAndUsage()
    {
        var result = await Client(Script(Ok(Answer(Pcm)))).SynthesizeAsync(Request(), Token);

        Assert.Equal("google-gemini", result.ProviderName);
        Assert.Equal("v1_tts_0001", result.ProviderRequestId);
        Assert.Equal(1, result.DurationSeconds);
        Assert.Equal(new GenerationUsage(40, 75, 115), result.Usage);
    }

    [Fact]
    public async Task PcmFormatReturnsTheRawSamples()
    {
        var result = await Client(Script(Ok(Answer(Pcm, "audio/l16;rate=24000")))).SynthesizeAsync(Request(format: "pcm"), Token);

        Assert.Equal("audio/L16;rate=24000", result.ContentType);
        Assert.Equal(Pcm, result.Content);
    }

    [Fact]
    public async Task AWavAnswerIsRewrappedNotDoubleWrapped()
    {
        var wav = Lari.AI.Providers.GoogleGemini.Wire.GeminiSpeechWire.ToWav(Pcm, 24000);

        var result = await Client(Script(Ok(Answer(wav)))).SynthesizeAsync(Request(), Token);

        Assert.Equal(wav, result.Content);
    }

    [Fact]
    public async Task TheLastAudioEntryOfTheModelOutputIsUsed()
    {
        var first = new byte[] { 1, 0, 1, 0 };
        var json = JsonSerializer.Serialize(new
        {
            id = "x",
            steps = new object[]
            {
                new
                {
                    type = "model_output",
                    content = new object[]
                    {
                        new { type = "audio", data = Convert.ToBase64String(first) },
                        new { type = "audio", data = Convert.ToBase64String(Pcm) }
                    }
                }
            }
        });

        var result = await Client(Script(Ok(json))).SynthesizeAsync(Request(format: "pcm"), Token);

        Assert.Equal(Pcm, result.Content);
    }

    [Fact]
    public async Task AnAnswerWithoutAudioIsNoOutput()
    {
        var json = "{\"id\":\"x\",\"status\":\"completed\",\"steps\":[{\"type\":\"model_output\",\"content\":[{\"type\":\"text\",\"text\":\"no\"}]}]}";

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(Script(Ok(json))).SynthesizeAsync(Request(), Token));

        Assert.Equal("no_output", exception.Code);
        Assert.False(exception.IsRetryable);
    }

    [Fact]
    public async Task AudioThatIsNotBase64IsAnInvalidResponse()
    {
        var json = "{\"id\":\"x\",\"status\":\"completed\",\"steps\":[{\"type\":\"model_output\",\"content\":[{\"type\":\"audio\",\"data\":\"***\"}]}]}";

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(Script(Ok(json))).SynthesizeAsync(Request(), Token));

        Assert.Equal("invalid_response", exception.Code);
    }

    [Fact]
    public async Task ASafetyRefusalIsPermanentAndNotRetried()
    {
        var handler = Script(Ok("{\"id\":\"x\",\"status\":\"blocked_by_safety\"}"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(handler).SynthesizeAsync(Request(), Token));

        Assert.Equal("safety_blocked", exception.Code);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AFailedStatusIsAGenerationFailure()
    {
        var exception = await Assert.ThrowsAsync<GeminiException>(
            () => Client(Script(Ok("{\"id\":\"x\",\"status\":\"failed\"}"))).SynthesizeAsync(Request(), Token));

        Assert.Equal("generation_failed", exception.Code);
    }

    [Fact]
    public async Task AnErrorMessageNamesTheModelAndNeverContainsTheKey()
    {
        var handler = Script(Respond(HttpStatusCode.Forbidden, "error-403.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(handler).SynthesizeAsync(Request(), Token));

        Assert.Equal("unauthorized", exception.Code);
        Assert.Contains("gemini-3.8-flash-tts", exception.Message);
        Assert.DoesNotContain(ApiKey, exception.ToString());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Quota429IsRetriedThenSucceeds()
    {
        var handler = Script(
            _ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero),
            Ok(Answer(Pcm)));

        var result = await Client(handler).SynthesizeAsync(Request(), Token);

        Assert.Equal(2, handler.Requests.Count);
        Assert.NotNull(result.Content);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A5xxIsAnUnknownOutcomeAndTheSpeechIsSentOnce(HttpStatusCode status)
    {
        var handler = Script(_ => HttpResponses.Status(status), Ok(Answer(Pcm)));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(handler).SynthesizeAsync(Request(), Token));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ATimeoutAfterTheRequestWasSentIsAnUnknownOutcomeAndNeverReplayed()
    {
        var handler = Script(_ => throw new TaskCanceledException("deadline"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(handler).SynthesizeAsync(Request(), Token));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AnOversizedAnswerIsRefused()
    {
        var handler = Script(Ok(Answer(Pcm)));

        var exception = await Assert.ThrowsAsync<GeminiException>(
            () => Client(handler, Options(o => o.MaxResponseBytes = 1000)).SynthesizeAsync(Request(), Token));

        Assert.Equal("response_too_large", exception.Code);
    }

    [Fact]
    public async Task ARedirectIsRefusedAndNeverFollowed()
    {
        var handler = Script(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });

        var exception = await Assert.ThrowsAsync<GeminiException>(() => Client(handler).SynthesizeAsync(Request(), Token));

        Assert.Equal("redirect_refused", exception.Code);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyTextIsRefusedBeforeAnyCall(string text)
    {
        var handler = Script(Ok(Answer(Pcm)));

        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).SynthesizeAsync(Request(text), Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InvalidInputsAreRefusedBeforeAnyCall()
    {
        var handler = Script(Ok(Answer(Pcm)));
        var client = Client(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(Request(new string('a', 8001)), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(Request(voice: "a/b"), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(Request() with { ModelId = "bad model" }, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(Request(format: "mp3"), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SynthesizeAsync(
            Request(settings: new Dictionary<string, string> { ["style"] = new string('s', 1001) }), Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ACallerCancellationIsNotWrapped()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client(Script(Ok(Answer(Pcm)))).SynthesizeAsync(Request(), cancelled.Token));
    }

    private sealed class NoHttpClientFactory(HttpClient? client = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client ?? new();
    }

    [Fact]
    public async Task TheFactoryBuildsAClientFromModuleParametersAndTheKeyOnlyTravelsAsAHeader()
    {
        var handler = Script(Ok(Answer(Pcm)));
        var factory = new GeminiSpeechClientFactory(new NoHttpClientFactory(new HttpClient(handler)));
        Assert.Equal("google-gemini-media", factory.ModuleName);

        var client = factory.CreateClient("google-gemini-media", new Dictionary<string, string>
        {
            ["ApiKey"] = ApiKey,
            ["SpeechModel"] = "gemini-3.8-flash-lite-tts",
            ["DefaultVoiceId"] = "Zephyr"
        });
        await client.SynthesizeAsync(Request(), Token);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(ApiKey, sent.Header("x-goog-api-key"));
        using var body = Body(sent);
        Assert.Equal("gemini-3.8-flash-lite-tts", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("Zephyr", body.RootElement.GetProperty("generation_config").GetProperty("speech_config")[0].GetProperty("voice").GetString());
    }

    [Fact]
    public void TheFactoryRefusesAMissingKeyAndAnInvalidVoiceWithoutEchoingIt()
    {
        var factory = new GeminiSpeechClientFactory(new NoHttpClientFactory());

        var missing = Assert.Throws<LariException>(() => factory.CreateClient("google-gemini-media", new Dictionary<string, string>()));
        var invalid = Assert.Throws<LariException>(() => factory.CreateClient(
            "google-gemini-media", new Dictionary<string, string> { ["ApiKey"] = "k", ["DefaultVoiceId"] = "bad/secret-voice" }));

        Assert.Contains("'ApiKey'", missing.Message);
        Assert.Equal(LariErrorCategory.InvalidRequest, invalid.Category);
        Assert.Contains("DefaultVoiceId", invalid.Message);
        Assert.DoesNotContain("secret-voice", invalid.Message);
    }

    [Fact]
    public void TheSpeechTimeoutIsLoweredToTheHostCeiling()
    {
        var options = GeminiOptionsBuilder.Build(
            new Dictionary<string, string> { ["ApiKey"] = "k", ["SpeechTimeoutSeconds"] = "600" },
            new GeminiHostPolicy { MaxTimeoutSeconds = 30 });

        Assert.Equal(30, options.SpeechTimeoutSeconds);
        Assert.Equal("gemini-3.8-flash-tts", options.SpeechModel);
        Assert.Equal("Kore", options.SpeechVoice);
    }

    [Fact]
    public void TheModuleRegistersTheSpeechFactoryAndDeclaresTheSpeechParameters()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddGoogleGeminiMedia();
        using var provider = services.BuildServiceProvider();

        var factory = Assert.Single(provider.GetServices<ISpeechSynthesisClientFactory>());
        Assert.Equal("google-gemini-media", factory.ModuleName);
        var descriptor = provider.GetServices<Lari.AI.Core.Modules.Domain.ModuleDescriptor>().Single(d => d.Name == "google-gemini-media");
        var names = descriptor.Parameters.Select(p => p.Name).ToArray();
        Assert.Contains("SpeechModel", names);
        Assert.Contains("DefaultVoiceId", names);
        Assert.Contains("SpeechTimeoutSeconds", names);
        Assert.DoesNotContain(descriptor.Parameters, p => p.Name != "ApiKey" && p.IsSecret);
    }

    [Fact]
    public void SpeechIsOffUntilTheHostRegistersTheMediaModule()
    {
        var chatOnly = new ServiceCollection();
        chatOnly.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        chatOnly.AddLogging();
        chatOnly.AddGoogleGeminiChat();
        using var chatProvider = chatOnly.BuildServiceProvider();
        Assert.Empty(chatProvider.GetServices<ISpeechSynthesisClientFactory>());

        var both = new ServiceCollection();
        both.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        both.AddLogging();
        both.AddGoogleGemini();
        using var bothProvider = both.BuildServiceProvider();
        Assert.Single(bothProvider.GetServices<ISpeechSynthesisClientFactory>());
    }
}
