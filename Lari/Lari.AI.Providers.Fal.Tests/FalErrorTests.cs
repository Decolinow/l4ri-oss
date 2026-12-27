using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.Fal.Exceptions;
using Lari.AI.Providers.Fal.Media;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.Fal.Tests.FalTestSupport;

namespace Lari.AI.Providers.Fal.Tests;

public sealed class FalErrorTests
{
    private static VideoImageGenerationRequest Request()
        => new("A slow push-in", [], "image/png", 5, null, SignedImage);

    private static GenerationJobHandle StoredHandle(string? cancelUrl = null) => new(
        "req-123",
        "fal",
        null,
        new Dictionary<string, string>
        {
            ["statusUrl"] = "https://queue.fal.run" + StatusPath,
            ["responseUrl"] = "https://queue.fal.run" + ResultPath,
            ["cancelUrl"] = cancelUrl ?? "https://queue.fal.run" + CancelPath,
            ["durationSeconds"] = "5"
        });

    [Fact]
    public async Task ACompletedStatusWithAnErrorIsFailedAndNothingIsDownloaded()
    {
        var handler = Handler(_ => "status-completed-error.json");

        var status = await Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Equal("internal_error", status.FailureCode);
        Assert.Contains("failed while rendering", status.FailureMessage);
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.Host == "v3.fal.media");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, FalErrorCategory.InvalidRequest)]
    [InlineData(HttpStatusCode.Unauthorized, FalErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, FalErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, FalErrorCategory.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity, FalErrorCategory.InvalidRequest)]
    public async Task SubmitErrors400To404ArePermanent(HttpStatusCode status, FalErrorCategory category)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(status, FixtureFile.ReadText("submit-422.json")));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(category, exception.Category);
        Assert.Equal(status, exception.StatusCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A429OnSubmitIsRetriedAfterRetryAfter()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero)
            : HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("submit-success.json")));

        var handle = await Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("req-123", handle.ProviderRequestId);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ASubmitAnswered503IsNotRepeatedBecauseItMayAlreadyBeQueued()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.Zero));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(FalErrorCategory.Unavailable, exception.Category);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AStatusCheckThatKeepsFailingWith503IsRetriedThreeTimesThenThrows()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.Zero));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken));

        Assert.Equal(FalErrorCategory.Unavailable, exception.Category);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task ARetryAfterAboveTheCapFailsAtOnceWithoutWaiting()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromHours(1)));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(FalErrorCategory.RateLimited, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARetryAfterAboveTheConfiguredCapFailsAtOnce()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(10)));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler, new Lari.AI.Providers.Fal.Configuration.FalOptions { ApiKey = "secret", MaxRetryAfterSeconds = 5 })
                .SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(FalErrorCategory.RateLimited, exception.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A429OnStatusWaitsAndContinues()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero)
            : HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("status-completed.json")));

        var status = await Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Completed, status.State);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task WhenPollingRunsOut_TheExceptionCarriesTheHandle()
    {
        var handler = Handler(_ => "status-in-progress.json");
        var client = Client(handler, Options(o => o.MaxPollAttempts = 2));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => client.GenerateFromImageAsync(Request(), TestContext.Current.CancellationToken));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.NotNull(exception.Handle);
        Assert.Equal("req-123", exception.Handle!.ProviderRequestId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task ATimeoutAfterSubmitWasSentIsNotRetried()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new TaskCanceledException("timed out"));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, FalCancelOutcome.Cancelled)]
    [InlineData(HttpStatusCode.Accepted, FalCancelOutcome.CancellationRequested)]
    [InlineData(HttpStatusCode.BadRequest, FalCancelOutcome.AlreadyCompleted)]
    [InlineData(HttpStatusCode.NotFound, FalCancelOutcome.NotFound)]
    public async Task CancelAsync_MapsTheFourOutcomes(HttpStatusCode status, FalCancelOutcome expected)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(status, """{"status":"X"}"""));

        var outcome = await Client(handler).CancelAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(expected, outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("https://queue.fal.run" + CancelPath, request.Uri!.ToString());
    }

    [Fact]
    public async Task CancelAsync_OfAnotherServerError_Throws()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<FalException>(
            () => Client(handler).CancelAsync(StoredHandle(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("http://queue.fal.run/fal-ai/kling-video/requests/req-123/cancel")]
    [InlineData("https://evil.example.test/fal-ai/kling-video/requests/req-123/cancel")]
    [InlineData("not a url")]
    public async Task AHandleWithAUrlOutsideTheQueueHostIsRefusedBeforeAnyRequest(string cancelUrl)
    {
        var handler = Handler();

        await Assert.ThrowsAnyAsync<Exception>(
            () => Client(handler).CancelAsync(StoredHandle(cancelUrl), TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AStatusUrlOutsideTheQueueHostIsNeverSentTheKey()
    {
        var handler = Handler();
        var handle = new GenerationJobHandle(
            "req-123", "fal", null, new Dictionary<string, string> { ["statusUrl"] = "https://evil.example.test/status" });

        await Assert.ThrowsAnyAsync<Exception>(
            () => Client(handler).GetStatusAsync(handle, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheApiKeyNeverAppearsInAnExceptionMessage()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.Unauthorized, """{"detail":"Invalid credentials: Key secret"}"""));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.DoesNotContain("secret", exception.Message);
        Assert.Contains("[redacted]", exception.Message);
    }

    [Fact]
    public async Task AnErrorBodyIsBoundedInTheMessage()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest, new string('x', 5000)));

        var exception = await Assert.ThrowsAsync<FalException>(
            () => Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(exception.Message.Length < 700);
    }
}
