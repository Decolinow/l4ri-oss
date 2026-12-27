using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Threads.Application;
using Lari.AI.Social.Threads.Configuration;
using Lari.AI.Social.Threads.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Threads.Tests;

public sealed class ThreadsApiClientTests
{
    [Fact]
    public async Task ATextPostCreatesAContainerAndThenPublishesIt()
    {
        var handler = new Handler();

        var result = await Publish(handler);

        Assert.True(result.IsSuccess);
        Assert.Equal("900", result.ExternalPostId);
        Assert.Equal(["/v1.0/7/threads", "/v1.0/100", "/v1.0/7/threads_publish"], handler.Calls);
    }

    [Fact]
    public async Task AFailedSecondStepIsReportedAndNotRetryable()
    {
        var result = await Publish(new Handler { PublishStatus = HttpStatusCode.InternalServerError });

        Assert.False(result.IsSuccess);
        Assert.False(result.Retryable);
        Assert.Equal(500, result.HttpStatus);
    }

    [Fact]
    public async Task ARateLimitIsRetryable()
    {
        var result = await Publish(new Handler { CreateStatus = HttpStatusCode.TooManyRequests });

        Assert.Equal(PublishErrorKinds.RateLimited, result.ErrorKind);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task ALostPublishAnswerIsOutcomeUnknownAndTheRetryReusesTheContainer()
    {
        var handler = new Handler { LosePublish = true };
        var store = new InMemoryThreadsContainerStore();

        var result = await Publish(handler, store);
        handler.ContainerStatus = "PUBLISHED";
        var retry = await Publish(handler, store);

        Assert.Equal(ThreadsErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(ThreadsErrorCodes.ContainerAlreadyPublished, retry.ErrorCode);
        Assert.Single(handler.Calls, call => call == "/v1.0/7/threads");
    }

    [Fact]
    public async Task ATextOverFiveHundredCharactersSendsNothing()
    {
        var handler = new Handler();
        var adapter = new ThreadsContentPublishingAdapter(Client(handler, null));

        var result = await adapter.PublishAsync(
            new PublishableContent("threads", new string('a', 501), [], IdempotencyKey: "k"), CancellationToken.None);

        Assert.Equal("caption_too_long", result.ErrorCode);
        Assert.Empty(handler.Calls);
    }

    private static Task<PublishResult> Publish(Handler handler, InMemoryThreadsContainerStore? store = null)
        => Client(handler, store).PublishAsync(
            new PublishableContent("threads", "hello", [], IdempotencyKey: "k", TenantId: "t"), null, "k", CancellationToken.None);

    private static ThreadsApiClient Client(Handler handler, InMemoryThreadsContainerStore? store)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.threads.net") },
            Options.Create(new ThreadsOptions { AccessToken = "token", UserId = "7" }),
            containerStore: store);

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public HttpStatusCode CreateStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode PublishStatus { get; init; } = HttpStatusCode.OK;
        public bool LosePublish { get; init; }
        public string ContainerStatus { get; set; } = "FINISHED";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(path);
            if (LosePublish && path == "/v1.0/7/threads_publish")
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset");
            }

            var (status, body) = path switch
            {
                "/v1.0/7/threads" => (CreateStatus, """{"id":"100"}"""),
                "/v1.0/7/threads_publish" => (PublishStatus, """{"id":"900"}"""),
                _ => (HttpStatusCode.OK, $$"""{"status":"{{ContainerStatus}}"}""")
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
