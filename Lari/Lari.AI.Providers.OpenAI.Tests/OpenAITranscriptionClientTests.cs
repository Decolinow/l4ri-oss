using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Transcription;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

public sealed class OpenAITranscriptionClientTests
{
    private const string Verbose = """
        {"text":" Hello there. General Kenobi. ","language":"english","duration":4.25,
         "segments":[{"start":0.0,"end":1.5,"text":" Hello there."},{"start":1.5,"end":4.25,"text":" General Kenobi."}],
         "usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}
        """;

    private static OpenAITranscriptionOptions Options(Action<OpenAITranscriptionOptions>? configure = null)
    {
        var options = new OpenAITranscriptionOptions { ApiKey = "sk-secret", BaseUrl = "https://api.example.test/v1", AllowedBaseHosts = ["example.test"] };
        configure?.Invoke(options);
        return options;
    }

    private static TranscriptionRequest Request(string? language = null) => new([1, 2, 3, 4], "audio/mpeg", Language: language);

    [Fact]
    public async Task PostsAMultipartFormWithTheKeyInTheHeaderAndMapsTheVerboseAnswer()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = HttpResponses.Json(HttpStatusCode.OK, Verbose);
            response.Headers.Add("x-request-id", "req_7");
            return response;
        });
        var client = new OpenAITranscriptionClient(Options(), new HttpClient(handler));

        var result = await client.TranscribeAsync(Request("pt"), TestContext.Current.CancellationToken);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://api.example.test/v1/audio/transcriptions", sent.Uri!.ToString());
        Assert.StartsWith("Bearer sk-secret", sent.Header("Authorization"));
        Assert.StartsWith("multipart/form-data", sent.Header("Content-Type"));
        var body = Encoding.Latin1.GetString(sent.BodyBytes);
        Assert.Contains("name=model", body);
        Assert.Contains("whisper-1", body);
        Assert.Contains("verbose_json", body);
        Assert.Contains("name=language", body);
        Assert.Contains("filename=audio.mp3", body);
        Assert.DoesNotContain("sk-secret", body);

        Assert.Equal("Hello there. General Kenobi.", result.Text);
        Assert.Equal("english", result.Language);
        Assert.Equal(4.25, result.DurationSeconds);
        Assert.Equal("req_7", result.ProviderRequestId);
        Assert.Equal("openai-transcription", result.ProviderName);
        Assert.Equal(15, result.Usage!.TotalTokens);
        Assert.Collection(
            result.Segments,
            first => Assert.Equal(new TranscriptionSegment(0, 1.5, "Hello there."), first),
            second => Assert.Equal(new TranscriptionSegment(1.5, 4.25, "General Kenobi."), second));
    }

    [Fact]
    public async Task RefusesEmptyOrTooLargeAudioAndABaseUrlOffTheAllowedHostsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, Verbose));

        await Assert.ThrowsAsync<ArgumentException>(() => new OpenAITranscriptionClient(Options(), new HttpClient(handler))
            .TranscribeAsync(new TranscriptionRequest([], "audio/mpeg"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => new OpenAITranscriptionClient(Options(o => o.MaxAudioBytes = 3), new HttpClient(handler))
            .TranscribeAsync(Request(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => new OpenAITranscriptionClient(Options(o => o.BaseUrl = "https://evil.test/v1"), new HttpClient(handler))
            .TranscribeAsync(Request(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => new OpenAITranscriptionClient(Options(o => o.BaseUrl = "http://api.example.test/v1"), new HttpClient(handler))
            .TranscribeAsync(Request(), TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AFailedStatusThrowsWithTheStatusAndWithoutTheKey_AndNothingIsRepeated()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down sk-secret"}}"""));
        var client = new OpenAITranscriptionClient(Options(), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.TranscribeAsync(Request(), TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.DoesNotContain("sk-secret", exception.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AnAnswerThatIsNotTheExpectedJsonOrIsTooLargeIsRefused()
    {
        var html = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "<html>oops</html>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => new OpenAITranscriptionClient(Options(), new HttpClient(html))
            .TranscribeAsync(Request(), TestContext.Current.CancellationToken));

        var big = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, Verbose));
        await Assert.ThrowsAsync<InvalidDataException>(() => new OpenAITranscriptionClient(Options(o => o.MaxResponseBytes = 20), new HttpClient(big))
            .TranscribeAsync(Request(), TestContext.Current.CancellationToken));
    }
}
