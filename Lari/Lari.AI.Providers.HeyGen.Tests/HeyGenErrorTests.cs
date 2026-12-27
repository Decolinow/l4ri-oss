using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.HeyGen.Exceptions;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.HeyGen.Tests.HeyGenTestSupport;

namespace Lari.AI.Providers.HeyGen.Tests;

public sealed class HeyGenErrorTests
{
    private static HttpResponseMessage Json(HttpStatusCode status, string fixture)
        => HttpResponses.Json(status, FixtureFile.ReadText(fixture));

    [Fact]
    public async Task A400InvalidParameterIsPermanentWithTheProviderCode()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.BadRequest, "create-400-invalid.json"));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.InvalidRequest, exception.Category);
        Assert.Equal("invalid_parameter", exception.ErrorCode);
        Assert.Contains("aspect_ratio is not supported", exception.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AFinishedVideoIsDeleted_AndOneStillBeingMadeIsLeftAlone()
    {
        var finished = new FakeHttpMessageHandler(request => request.Method == HttpMethod.Delete
            ? HttpResponses.Status(HttpStatusCode.OK)
            : Json(HttpStatusCode.OK, "get-completed.json"));
        var running = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.OK, "get-processing.json"));

        Assert.Equal(GenerationJobDeletion.Deleted, await Client(finished).DeleteAsync(StoredHandle(), TestContext.Current.CancellationToken));
        Assert.Equal(GenerationJobDeletion.JobActive, await Client(running).DeleteAsync(StoredHandle(), TestContext.Current.CancellationToken));

        Assert.Equal(HttpMethod.Delete, finished.Requests[^1].Method);
        Assert.Single(running.Requests);
    }

    [Fact]
    public async Task AVideoHeyGenNoLongerKnowsCountsAsDeleted()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NotFound));

        Assert.Equal(GenerationJobDeletion.Deleted, await Client(handler).DeleteAsync(StoredHandle(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A401IsPermanent()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.Unauthorized));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.Unauthorized, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A409ResourceNotReadyIsRetried()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? Retry(Json(HttpStatusCode.Conflict, "create-409-ready.json"))
            : Json(HttpStatusCode.OK, "create-image-audio-success.json"));

        var handle = await Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken);

        Assert.Equal("vid-1", handle.ProviderRequestId);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A409RequestInProgressIsRetriedWithTheSameKey()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? Retry(Json(HttpStatusCode.Conflict, "create-409-in-progress.json"))
            : Json(HttpStatusCode.OK, "create-image-audio-success.json"));

        await Client(handler).SubmitAsync(UrlAudioRequest(), "attempt-1", TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("attempt-1", r.Header("Idempotency-Key")));
    }

    [Fact]
    public async Task A409ConflictFromAReusedKeyIsPermanent()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(HttpStatusCode.Conflict, "create-409-conflict.json"));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.Conflict, exception.Category);
        Assert.Equal("conflict", exception.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A429IsRetriedAfterRetryAfter()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero)
            : Json(HttpStatusCode.OK, "create-image-audio-success.json"));

        await Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AQuotaExceeded429IsPermanent()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.TooManyRequests, """{"error":{"code":"quota_exceeded","message":"Quota reached."}}"""));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal("quota_exceeded", exception.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AServerErrorIsRetriedThreeTimesThenThrows()
    {
        var handler = new FakeHttpMessageHandler(_ => Retry(HttpResponses.Status(HttpStatusCode.BadGateway)));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.Unavailable, exception.Category);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task AServerErrorOnACreateWithoutAKeyIsNotRepeatedBecauseItMayAlreadyBeBilled()
    {
        var handler = new FakeHttpMessageHandler(_ => Retry(HttpResponses.Status(HttpStatusCode.BadGateway)));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), null, TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.Unavailable, exception.Category);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARetryAfterAboveTheCapFailsAtOnceWithoutWaiting()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromHours(1)));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.RateLimited, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARetryAfterAboveTheConfiguredCapFailsAtOnce()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(10)));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler, new Lari.AI.Providers.HeyGen.Configuration.HeyGenOptions { ApiKey = "secret", MaxRetryAfterSeconds = 5 })
                .SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.Equal(HeyGenErrorCategory.RateLimited, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AFailedVideoIsFailedWithCodeAndMessageAndNothingIsDownloaded()
    {
        var handler = Handler(_ => "get-failed.json");

        var status = await Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Equal("audio_too_short", status.FailureCode);
        Assert.Equal("The audio is too short.", status.FailureMessage);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.Host == "files.heygen.ai");
    }

    [Fact]
    public async Task ATimeoutAfterCreateWasSentIsNotRetriedWithoutAKey()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new TaskCanceledException("timed out"));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), null, TestContext.Current.CancellationToken));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ATimeoutAfterCreateWasSentIsRetriedOnceWithAKey()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? throw new TaskCanceledException("timed out")
            : Json(HttpStatusCode.OK, "create-image-audio-success.json"));

        var handle = await Client(handler).SubmitAsync(UrlAudioRequest(), "attempt-1", TestContext.Current.CancellationToken);

        Assert.Equal("vid-1", handle.ProviderRequestId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("attempt-1", r.Header("Idempotency-Key")));
    }

    [Fact]
    public async Task ATimeoutThatRepeatsWithAKeyIsRetriedOnlyOnce()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new TaskCanceledException("timed out"));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "attempt-1", TestContext.Current.CancellationToken));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task WhenPollingRunsOut_TheExceptionCarriesTheHandle()
    {
        var handler = Handler(_ => "get-processing.json");
        var client = Client(handler, Options(o => o.MaxPollAttempts = 2));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => client.GenerateAsync(UrlAudioRequest(), TestContext.Current.CancellationToken));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.Equal("vid-1", exception.Handle!.ProviderRequestId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task TheApiKeyNeverAppearsInAnExceptionMessage()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.Unauthorized, """{"error":{"code":"unauthorized","message":"Bad key secret"}}"""));

        var exception = await Assert.ThrowsAsync<HeyGenException>(
            () => Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken));

        Assert.DoesNotContain("secret", exception.Message);
        Assert.Contains("[redacted]", exception.Message);
    }

    // Keeps the test fast: the wait before the retry is the answer's Retry-After.
    private static HttpResponseMessage Retry(HttpResponseMessage response)
    {
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }
}
