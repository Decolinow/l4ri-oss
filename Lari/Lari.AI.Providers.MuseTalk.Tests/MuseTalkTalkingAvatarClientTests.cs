using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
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
    public async Task SubmitSendsTheRequestedAspectRatioToTheService()
    {
        string? requestBody = null;
        using var httpClient = CreateHttpClient((request, _) =>
        {
            requestBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.Accepted, """{"job_id":"c2af4105-b3ec-42e2-a908-9d173b0893b0","duration_seconds":4,"fps":25}""");
        });
        var client = CreateClient(httpClient);

        await client.SubmitAsync(ImageRequest() with { AspectRatio = "9:16" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(requestBody);
        Assert.Contains("name=aspect_ratio", requestBody);
        Assert.Contains("9:16", requestBody);
    }

    [Fact]
    public async Task SubmitRejectsAnUnsupportedAspectRatioBeforeCallingTheService()
    {
        var called = false;
        using var httpClient = CreateHttpClient((_, _) =>
        {
            called = true;
            return Json(HttpStatusCode.Accepted, "{}");
        });
        var client = CreateClient(httpClient);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(
            ImageRequest() with { AspectRatio = "16:10" },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(called);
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

    [Theory]
    [InlineData(HttpStatusCode.NoContent, GenerationJobDeletion.Deleted)]
    [InlineData(HttpStatusCode.NotFound, GenerationJobDeletion.Deleted)]
    [InlineData(HttpStatusCode.Conflict, GenerationJobDeletion.JobActive)]
    public async Task DeleteCallsLocalServiceAndReportsTheOutcome(HttpStatusCode status, GenerationJobDeletion expected)
    {
        var requests = new List<(HttpMethod Method, string Path, string? Authorization)>();
        using var httpClient = CreateHttpClient((request, _) =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString()));
            return new HttpResponseMessage(status);
        });
        IDeletableGenerationClient client = CreateClient(httpClient, apiKey: "service-token");

        var outcome = await client.DeleteAsync(new GenerationJobHandle(JobId, "musetalk"), TestContext.Current.CancellationToken);

        Assert.Equal(expected, outcome);
        Assert.Equal((HttpMethod.Delete, $"/v1/jobs/{JobId}", "Bearer service-token"), Assert.Single(requests));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "service_error", false)]
    [InlineData(HttpStatusCode.MethodNotAllowed, "service_error", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "gpu_unavailable", true)]
    public async Task DeleteThrowsOnOtherFailureStatuses(HttpStatusCode status, string errorCode, bool retryable)
    {
        using var httpClient = CreateHttpClient((_, _) => new HttpResponseMessage(status));
        var client = CreateClient(httpClient);

        var exception = await Assert.ThrowsAsync<MuseTalkException>(() => client.DeleteAsync(
            new GenerationJobHandle(JobId, "musetalk"), TestContext.Current.CancellationToken));

        Assert.Equal(errorCode, exception.ErrorCode);
        Assert.Equal(retryable, exception.Retryable);
    }

    [Fact]
    public async Task DeleteReportsAnUnreachableServiceAsRetryable()
    {
        using var httpClient = CreateHttpClient((_, _) => throw new HttpRequestException("connection refused"));
        var client = CreateClient(httpClient);

        var exception = await Assert.ThrowsAsync<MuseTalkException>(() => client.DeleteAsync(
            new GenerationJobHandle(JobId, "musetalk"), TestContext.Current.CancellationToken));

        Assert.Equal("service_unavailable", exception.ErrorCode);
        Assert.True(exception.Retryable);
    }

    [Fact]
    public async Task DeleteRefusesAForeignHandleBeforeNetworkCall()
    {
        var requests = 0;
        using var httpClient = CreateHttpClient((_, _) =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = CreateClient(httpClient);

        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAsync(
            new GenerationJobHandle(JobId, "other"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAsync(
            new GenerationJobHandle("../jobs", "musetalk"), TestContext.Current.CancellationToken));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task FetchingTheResultNeverDeletesTheJobSoItCanBeDownloadedAgain()
    {
        var methods = new List<HttpMethod>();
        using var httpClient = CreateHttpClient((request, _) =>
        {
            methods.Add(request.Method);
            return request.RequestUri!.AbsolutePath.EndsWith("/result", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Mp4) }
                : Json(HttpStatusCode.OK, """{"status":"completed","duration_seconds":4}""");
        });
        var client = CreateClient(httpClient);
        var handle = new GenerationJobHandle(JobId, "musetalk");

        await client.GetResultAsync(handle, TestContext.Current.CancellationToken);
        var again = await client.GetResultAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal(Mp4, again.Video.Content);
        Assert.All(methods, method => Assert.Equal(HttpMethod.Get, method));
    }

    [Fact]
    public async Task AResultWithoutAContentLengthIsStillCappedWhileItIsRead()
    {
        using var httpClient = CreateHttpClient((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/result", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new UndeclaredLengthContent(2048) }
            : Json(HttpStatusCode.OK, """{"status":"completed","duration_seconds":4}"""));
        var client = new MuseTalkTalkingAvatarClient(new MuseTalkOptions
        {
            BaseUrl = "http://localhost:8091",
            TimeoutSeconds = 30,
            MaxResultBytes = 1024
        }, httpClient);

        var exception = await Assert.ThrowsAsync<MuseTalkException>(
            () => client.GetResultAsync(new GenerationJobHandle(JobId, "musetalk"), TestContext.Current.CancellationToken));

        Assert.Equal("result_too_large", exception.ErrorCode);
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

    [Fact]
    public async Task SubmitUsesRequestFramesPerSecondOverrideAndRejectsOutOfRangeValues()
    {
        string? requestBody = null;
        using var httpClient = CreateHttpClient((request, _) =>
        {
            requestBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.Accepted, """{"job_id":"c2af4105-b3ec-42e2-a908-9d173b0893b0","duration_seconds":4,"fps":30}""");
        });
        var client = CreateClient(httpClient);

        var handle = await client.SubmitAsync(ImageRequest() with { FramesPerSecond = 30 }, "fps-key", TestContext.Current.CancellationToken);

        Assert.Equal("30", handle.ProviderData!["fps"]);
        Assert.NotNull(requestBody);
        Assert.Contains("name=fps\r\n\r\n30", requestBody);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(
            ImageRequest() with { FramesPerSecond = 14 }, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(
            ImageRequest() with { FramesPerSecond = 31 }, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(14)]
    [InlineData(31)]
    public async Task FramesPerSecondOutsideTheServiceRangeIsRefusedBeforeNetworkCall(int fps)
    {
        var requests = 0;
        using var httpClient = CreateHttpClient((_, _) =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        var client = CreateClient(httpClient);
        var configured = new MuseTalkTalkingAvatarClient(
            new MuseTalkOptions { BaseUrl = "http://localhost:8091", FramesPerSecond = fps }, httpClient);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(
            ImageRequest() with { FramesPerSecond = fps }, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => configured.SubmitAsync(
            ImageRequest(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"detail":{"error_code":"duration_limit","message":"too long"}}""", "duration_limit", false)]
    [InlineData(HttpStatusCode.Unauthorized, """{"detail":{"error_code":"unauthorized","message":"Invalid service token."}}""", "unauthorized", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"detail":{"error_code":"service_not_configured","message":"x"}}""", "service_not_configured", true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"detail":[{"loc":["body","fps"],"msg":"bad"}]}""", "service_error", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error_code":"not a code!"}""", "service_error", false)]
    public async Task TheErrorCodeOfTheServiceIsReported(HttpStatusCode status, string body, string errorCode, bool retryable)
    {
        using var httpClient = CreateHttpClient((_, _) => Json(status, body));
        var client = CreateClient(httpClient);

        var exception = await Assert.ThrowsAsync<MuseTalkException>(
            () => client.SubmitAsync(ImageRequest(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(errorCode, exception.ErrorCode);
        Assert.Equal(retryable, exception.Retryable);
    }

    [Theory]
    [InlineData("gpu_busy", true)]
    [InlineData("gpu_unavailable", true)]
    [InlineData("reference_image_invalid", false)]
    public async Task AJobThatFailedForLackOfTheGpuCanBeSubmittedAgain(string errorCode, bool retryable)
    {
        using var httpClient = CreateHttpClient((request, _) => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Accepted, $$"""{"job_id":"{{JobId}}","fps":25}""")
            : Json(HttpStatusCode.OK, $$"""{"status":"failed","error_code":"{{errorCode}}"}"""));
        var client = CreateClient(httpClient);

        var exception = await Assert.ThrowsAsync<MuseTalkException>(
            () => client.GenerateAsync(ImageRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(errorCode, exception.ErrorCode);
        Assert.Equal(retryable, exception.Retryable);
    }

    private static TalkingAvatarGenerationRequest ImageRequest()
        => new(Image: [1, 2, 3], ImageContentType: "image/png", Audio: [4, 5, 6], AudioContentType: "audio/mpeg");

    private static HttpClient CreateHttpClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response)
        => new(new Handler(response));

    private static MuseTalkTalkingAvatarClient CreateClient(HttpClient httpClient, string? apiKey = null)
        => new(new MuseTalkOptions
        {
            BaseUrl = "http://localhost:8091",
            ApiKey = apiKey ?? string.Empty,
            TimeoutSeconds = 30,
            PollIntervalSeconds = 1,
            MaxDurationSeconds = 30
        }, httpClient);

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // Like a chunked answer: the length is not known before the body is read.
    private sealed class UndeclaredLengthContent(int length) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(new byte[length]).AsTask();

        protected override bool TryComputeLength(out long computed)
        {
            computed = 0;
            return false;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response(request, cancellationToken));
    }
}
