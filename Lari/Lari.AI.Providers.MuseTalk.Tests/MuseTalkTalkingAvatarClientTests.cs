using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.MuseTalk.Configuration;
using Lari.AI.Providers.MuseTalk.Exceptions;
using Lari.AI.Providers.MuseTalk.Media;
using Xunit;

namespace Lari.AI.Providers.MuseTalk.Tests;

public sealed class MuseTalkTalkingAvatarClientTests
{
    private static readonly byte[] Mp4 = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 0, 0, 0, 0];
    private const string JobId = "c2af4105-b3ec-42e2-a908-9d173b0893b0";

    [Fact]
    public async Task SubmitUploadsImageAndAudioAndReturnsResumableHandle()
    {
        string? requestBody = null;
        string? idempotencyKey = null;
        using var httpClient = CreateHttpClient((request, _) =>
        {
            requestBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            idempotencyKey = request.Headers.GetValues("Idempotency-Key").Single();
            return Json(HttpStatusCode.Accepted, """{"job_id":"c2af4105-b3ec-42e2-a908-9d173b0893b0","duration_seconds":4,"fps":25}""");
        });
        var client = CreateClient(httpClient);

        var handle = await client.SubmitAsync(ImageRequest(), "request-key", TestContext.Current.CancellationToken);

        Assert.Equal(JobId, handle.ProviderRequestId);
        Assert.Equal("musetalk", handle.ProviderName);
        Assert.Equal("request-key", idempotencyKey);
        Assert.Contains("reference_image", requestBody);
        Assert.Contains("audio", requestBody);
        Assert.Contains("model_id", requestBody);
        Assert.Contains("musetalk-1.5", requestBody);
    }

    [Fact]
    public async Task VideoReferenceCanBePolledAndDownloadedAsMp4()
    {
        using var httpClient = CreateHttpClient((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/v1/talking-avatar/jobs" => Json(HttpStatusCode.Accepted, $"{{\"job_id\":\"{JobId}\",\"duration_seconds\":4,\"fps\":25}}"),
            $"/v1/jobs/{JobId}" => Json(HttpStatusCode.OK, """{"status":"completed","progress":100,"stage":"completed","duration_seconds":4,"fps":25}"""),
            $"/v1/jobs/{JobId}/result" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Mp4) { Headers = { ContentType = new("video/mp4") } }
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var client = CreateClient(httpClient);

        var result = await client.GenerateAsync(new TalkingAvatarGenerationRequest(
            Video: [1, 2, 3], VideoContentType: "video/mp4", Audio: [4, 5, 6], AudioContentType: "audio/mpeg"), TestContext.Current.CancellationToken);

        Assert.Equal(Mp4, result.Video.Content);
        Assert.Equal("video/mp4", result.Video.ContentType);
        Assert.Equal(4, result.Video.DurationSeconds);
        Assert.Equal("musetalk", result.ProviderName);
    }

    [Fact]
    public async Task CancelCallsLocalService()
    {
        var cancelled = false;
        using var httpClient = CreateHttpClient((request, _) =>
        {
            cancelled = request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == $"/v1/jobs/{JobId}/cancel";
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = CreateClient(httpClient);

        await client.CancelAsync(new GenerationJobHandle(JobId, "musetalk"), TestContext.Current.CancellationToken);

        Assert.True(cancelled);
    }

    [Fact]
    public async Task RefusesScriptsRemoteUrlsAndOversizedInputsBeforeNetworkCall()
    {
        var requests = 0;
        using var httpClient = CreateHttpClient((_, _) =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        var client = CreateClient(httpClient);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(new TalkingAvatarGenerationRequest(
            ImageUri: "https://example.test/a.png", ScriptText: "hi", VoiceProfileId: "voice"), cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(new TalkingAvatarGenerationRequest(
            Image: [1], ImageContentType: "image/png", AudioUri: "https://example.test/a.mp3"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task MapsServiceUnavailableToRetryableGpuFailure()
    {
        using var httpClient = CreateHttpClient((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{\"error_code\":\"gpu_unavailable\"}")
        });
        var client = CreateClient(httpClient);

        var exception = await Assert.ThrowsAsync<MuseTalkException>(() => client.SubmitAsync(ImageRequest(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("gpu_unavailable", exception.ErrorCode);
        Assert.True(exception.Retryable);
    }

    private static TalkingAvatarGenerationRequest ImageRequest()
        => new(Image: [1, 2, 3], ImageContentType: "image/png", Audio: [4, 5, 6], AudioContentType: "audio/mpeg");

    private static HttpClient CreateHttpClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response)
        => new(new Handler(response));

    private static MuseTalkTalkingAvatarClient CreateClient(HttpClient httpClient)
        => new(new MuseTalkOptions
        {
            BaseUrl = "http://localhost:8091",
            TimeoutSeconds = 30,
            PollIntervalSeconds = 1,
            MaxDurationSeconds = 30
        }, httpClient);

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response(request, cancellationToken));
    }
}
