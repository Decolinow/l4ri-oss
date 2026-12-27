using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Chat;

/// <summary>Z.ai repeats a request it could not serve before any of the answer was read, by the one common policy. No network.</summary>
public sealed class ZAIChatClientRetryTests
{
    private const string Completion = """{"id":"r","model":"glm","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";

    [Fact]
    public async Task ATransientFailureIsRepeatedAndTheSecondAnswerIsReturned()
    {
        var handler = new Scripted(Failure(HttpStatusCode.ServiceUnavailable), Failure(HttpStatusCode.TooManyRequests), Ok());
        using var client = Client(handler, maxRetries: 2);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task TheRepeatsStopAtTheConfiguredCountAndTheFailureKeepsItsCategoryAndRetryAfter()
    {
        var handler = new Scripted(Failure(HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.Zero), Failure(HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.Zero));
        using var client = Client(handler, maxRetries: 1);

        var failure = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.RateLimited, failure.Category);
        Assert.Equal(TimeSpan.Zero, failure.RetryAfter);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ARefusalOfTheRequestOrAHugeRetryAfterIsNotRepeated()
    {
        var refused = new Scripted(Failure(HttpStatusCode.BadRequest));
        using (var client = Client(refused, maxRetries: 3))
        {
            await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));
        }

        var waitLong = new Scripted(Failure(HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromMinutes(10)));
        using (var client = Client(waitLong, maxRetries: 3))
        {
            var failure = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromMinutes(10), failure.RetryAfter);
        }

        Assert.Equal(1, refused.Calls);
        Assert.Equal(1, waitLong.Calls);
    }

    [Fact]
    public async Task AGatewayFailureIsReportedAsAnUnavailableModel()
    {
        var handler = new Scripted(Failure(HttpStatusCode.BadGateway));
        using var client = Client(handler, maxRetries: 0);

        var failure = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ModelUnavailable, failure.Category);
        Assert.Equal(1, handler.Calls);
    }

    private static ZAIChatClient Client(Scripted handler, int maxRetries)
        => new(
            new ZAIOptions { ApiKey = "test-key", Model = "glm", MaxRetries = maxRetries, RetryBaseDelayMs = 0 },
            new HttpClient(handler));

    private static HttpResponseMessage Ok()
        => new(HttpStatusCode.OK) { Content = new StringContent(Completion, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Failure(HttpStatusCode status, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("{\"error\":{\"message\":\"no\"}}") };
        if (retryAfter is { } wait)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
        }

        return response;
    }

    private sealed class Scripted(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responses.Count > 1 ? _responses.Dequeue() : _responses.Peek());
        }
    }
}
