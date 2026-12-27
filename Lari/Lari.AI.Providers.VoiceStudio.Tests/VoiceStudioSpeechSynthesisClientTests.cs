using System.Net;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.VoiceStudio.Exceptions;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

public sealed class VoiceStudioSpeechSynthesisClientTests
{
    [Fact]
    public async Task Synthesize_PostsTheDocumentedRouteAndBody()
    {
        var handler = Support.AudioHandler();
        var client = Support.Speech(handler);

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest(
            "Hello", "voice-1", Settings: new Dictionary<string, string> { ["Instructions"] = "calmly", ["SPEED"] = "1.25" }));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://localhost:3900/v1/audio/speech", request.Uri!.ToString());
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal("Hello", root.GetProperty("input").GetString());
        Assert.Equal("voice-1", root.GetProperty("voice").GetString());
        Assert.Equal("mp3", root.GetProperty("response_format").GetString());
        Assert.Equal("tts-1", root.GetProperty("model").GetString());
        Assert.Equal("calmly", root.GetProperty("instructions").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("speed").ValueKind);
        Assert.Equal(1.25, root.GetProperty("speed").GetDouble());
        Assert.Equal(Support.Audio, result.Content);
        Assert.Equal("audio/mpeg", result.ContentType);
        Assert.Equal("voicestudio", result.ProviderName);
    }

    [Fact]
    public async Task Synthesize_AcceptsTheInstructAliasAndDropsANonNumericSpeed()
    {
        var handler = Support.AudioHandler();
        var client = Support.Speech(handler);

        await client.SynthesizeAsync(new SpeechSynthesisRequest(
            "Hello", "voice-1", Settings: new Dictionary<string, string> { ["INSTRUCT"] = "whisper", ["speed"] = "fast" }));

        using var body = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("whisper", body.RootElement.GetProperty("instructions").GetString());
        Assert.False(body.RootElement.TryGetProperty("speed", out _));
    }

    [Theory]
    [InlineData("pt", "pt")]
    [InlineData(null, null)]
    public async Task Synthesize_SendsTheLanguageOnlyWhenTheRequestNamesOne(string? requested, string? sent)
    {
        var handler = Support.AudioHandler();
        var client = Support.Speech(handler);

        await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello", "voice-1", LanguageCode: requested));

        using var body = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal(sent, body.RootElement.TryGetProperty("language", out var language) ? language.GetString() : null);
    }

    [Fact]
    public async Task Synthesize_RequestModelAndFormatOverrideTheOptions()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(Support.Audio, "audio/wav"));
        var client = Support.Speech(handler);

        await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello", "voice-1", ModelId: "engine-x", OutputFormat: "wav"));

        using var body = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("engine-x", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("wav", body.RootElement.GetProperty("response_format").GetString());
    }

    [Theory]
    [InlineData("Hello", "voice-1", "ogg")]
    [InlineData("   ", "voice-1", null)]
    [InlineData("Hello", "  ", null)]
    [InlineData("Hello", null, null)]
    public async Task Synthesize_InvalidInput_ThrowsBeforeAnyRequest(string text, string? voice, string? format)
    {
        var handler = Support.AudioHandler();
        var client = Support.Speech(handler);

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest(text, voice, OutputFormat: format)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Synthesize_TextAboveTheLimit_ThrowsBeforeAnyRequest()
    {
        var handler = Support.AudioHandler();
        var client = Support.Speech(handler, o => o.MaxTextCharacters = 5);

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("123456", "voice-1")));
        Assert.Empty(handler.Requests);
        await client.SynthesizeAsync(new SpeechSynthesisRequest("12345", "voice-1"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Synthesize_SendsTheBearerKeyOnlyWhenConfigured()
    {
        var keyed = Support.AudioHandler();
        await Support.Speech(keyed, o => o.ApiKey = "secret").SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v"));
        Assert.Equal("Bearer secret", keyed.Requests[0].Header("Authorization"));

        var anonymous = Support.AudioHandler();
        await Support.Speech(anonymous).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v"));
        Assert.Null(anonymous.Requests[0].Header("Authorization"));
    }

    [Fact]
    public async Task Synthesize_EmptyBodyOrNonAudioContentType_Throws()
    {
        var empty = new FakeHttpMessageHandler(_ => HttpResponses.Bytes([], "audio/mpeg"));
        await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(empty).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));

        var html = new FakeHttpMessageHandler(_ => HttpResponses.Bytes([1, 2], "text/html"));
        await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(html).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
    }

    [Fact]
    public async Task Synthesize_MissingContentType_IsInferredFromTheOutputFormat()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Support.Audio) });
        var client = Support.Speech(handler);

        var mp3 = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v"));
        // Pinned quirk: the fallback follows the configured OutputFormat, not a request-level override.
        var overridden = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v", OutputFormat: "flac"));
        var flac = await Support.Speech(handler, o => o.OutputFormat = "flac").SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v"));

        Assert.Equal("audio/mpeg", mp3.ContentType);
        Assert.Equal("audio/mpeg", overridden.ContentType);
        Assert.Equal("audio/flac", flac.ContentType);
    }

    [Fact]
    public async Task Synthesize_ResponseAboveTheLimit_ThrowsForDeclaredAndStreamedLength()
    {
        var declared = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[10], "audio/mpeg"));
        await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(declared, o => o.MaxResponseBytes = 5).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));

        var streamed = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new Support.UnknownLengthContent(new byte[10]) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
            return response;
        });
        await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(streamed, o => o.MaxResponseBytes = 5).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
    }

    [Fact]
    public async Task Synthesize_NonSuccess_MapsTheErrorDetail()
    {
        var detail = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.BadRequest, "{\"detail\":\"voice not found\"}"));
        var ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(detail).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("voice not found", ex.Message);
        Assert.Contains("400", ex.Message);

        var nested = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"engine crashed\"}}"));
        ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(nested).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Contains("engine crashed", ex.Message);

        var raw = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream down") });
        ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(raw).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
        Assert.Contains("upstream down", ex.Message);

        var bare = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable));
        ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(bare).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
        Assert.Equal("VoiceStudio returned HTTP 503.", ex.Message);
    }

    [Fact]
    public async Task Synthesize_ErrorBodyAboveTheCap_IsNotEchoed()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new Support.UnknownLengthContent(System.Text.Encoding.UTF8.GetBytes(new string('x', 20000)))
        });

        var ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(handler).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));

        // Pinned quirk: a body past the 8,192-byte cap is refused (a size-limit message) instead of being truncated.
        Assert.Contains("8192", ex.Message);
        Assert.True(ex.Message.Length < 200);
    }

    [Fact]
    public async Task Synthesize_ErrorBodyAtTheCap_IsIncludedInFull()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(new string('y', 8192))
        });

        var ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Speech(handler).SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));

        Assert.Contains(new string('y', 8192), ex.Message);
    }

    [Fact]
    public async Task Synthesize_RequestOutlivingTheTimeout_ThrowsVoiceStudioException_ButCallerCancellationPropagates()
    {
        var client = Support.Speech(new Support.HangingHandler(), o => o.TimeoutSeconds = 1);
        var ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
        Assert.Contains("timed out", ex.Message);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v"), cts.Token));
    }

    [Fact]
    public async Task Synthesize_ConnectionFailure_ThrowsVoiceStudioException()
    {
        var client = Support.Speech(new Support.ThrowingHandler(new HttpRequestException("refused")));

        var ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("Hi", "v")));
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }
}
