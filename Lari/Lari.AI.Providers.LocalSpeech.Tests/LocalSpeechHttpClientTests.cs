using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Providers.LocalSpeech.Configuration;
using Lari.AI.Providers.LocalSpeech.Http;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.LocalSpeech.Tests;

public sealed class LocalSpeechHttpClientTests
{
    private static readonly Dictionary<string, string> NoConfig = [];

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static LocalSpeechClientFactory Factory(FakeHttpMessageHandler handler, LocalSpeechHostPolicy? policy = null)
        => new(new SingleClientFactory(handler), Options.Create(policy ?? new LocalSpeechHostPolicy()));

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Transcription_SendsTheRawAudioAndReadsTheAnswer()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.OK,
            """{"text":"Bom dia.","language":"pt","durationMs":1830,"model":"faster-whisper-small","segments":[{"startMs":0,"endMs":1600,"text":"Bom dia."}]}"""));
        var client = ((ITranscriptionClientFactory)Factory(handler)).CreateClient("local-speech", NoConfig);

        var result = await client.TranscribeAsync(new TranscriptionRequest([1, 2, 3], "audio/webm;codecs=opus", Language: "pt-BR"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://localhost:9120/v1/transcriptions?language=pt-BR", request.Uri!.AbsoluteUri);
        Assert.Equal([1, 2, 3], request.BodyBytes);
        Assert.Null(request.Header("Authorization"));
        Assert.Equal("Bom dia.", result.Text);
        Assert.Equal(1.83, result.DurationSeconds);
        Assert.Equal(1.6, Assert.Single(result.Segments).EndSeconds);
    }

    [Fact]
    public async Task Speech_SendsTheDefaultVoiceAndTheTokenFromTheFile()
    {
        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "test-token\n");
            var handler = new FakeHttpMessageHandler(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9, 9]) };
                response.Content.Headers.ContentType = new("audio/ogg");
                response.Headers.Add("X-Duration-Ms", "1500");
                return response;
            });
            var client = ((ISpeechSynthesisClientFactory)Factory(handler, new LocalSpeechHostPolicy { TokenFile = tokenFile }))
                .CreateClient("local-speech", NoConfig);

            var result = await client.SynthesizeAsync(new SpeechSynthesisRequest(
                "Bom dia.", OutputFormat: "opus",
                Settings: new Dictionary<string, string> { [VoiceSynthesisSettings.Speed] = "1.2" }));

            var request = Assert.Single(handler.Requests);
            Assert.Equal("""{"text":"Bom dia.","format":"ogg","voice":"pf_dora","speed":1.2}""", request.Body);
            Assert.Equal("Bearer test-token", request.Header("Authorization"));
            Assert.Equal("audio/ogg", result.ContentType);
            Assert.Equal(2, result.DurationSeconds);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task AServiceError_KeepsItsCodeAndCategory()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.RequestEntityTooLarge,
            """{"error":{"code":"audio_too_long","message":"Too long."}}"""));
        var client = ((ITranscriptionClientFactory)Factory(handler)).CreateClient("local-speech", NoConfig);

        var error = await Assert.ThrowsAsync<LariException>(() => client.TranscribeAsync(new TranscriptionRequest([1], "audio/wav")));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains("audio_too_long", error.Message);
    }

    [Theory]
    [InlineData("https://api.example.test")]
    [InlineData("http://8.8.8.8:9120")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://10.0.0.7:9120")]
    [InlineData("ftp://localhost")]
    public void AnAddressThatIsNotAnAcceptedInternalOne_IsRefused(string baseUrl)
    {
        var factory = (ITranscriptionClientFactory)Factory(new FakeHttpMessageHandler(_ => new HttpResponseMessage()));

        Assert.Throws<ArgumentException>(() => factory.CreateClient("local-speech", new Dictionary<string, string> { ["BaseUrl"] = baseUrl }));
    }

    [Fact]
    public void AListedPublicAddress_IsStillRefused()
    {
        var factory = (ITranscriptionClientFactory)Factory(
            new FakeHttpMessageHandler(_ => new HttpResponseMessage()), new LocalSpeechHostPolicy { AllowedBaseHosts = ["8.8.8.8"] });

        Assert.Throws<ArgumentException>(() => factory.CreateClient("local-speech", new Dictionary<string, string> { ["BaseUrl"] = "http://8.8.8.8" }));
    }

    [Fact]
    public async Task AListedNameThatResolvesToAPublicAddress_IsNotConnected()
    {
        using var client = new HttpClient(LocalSpeechHttpHandler.Create((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") })));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://voice-realtime:9120/healthz"));
    }
}
