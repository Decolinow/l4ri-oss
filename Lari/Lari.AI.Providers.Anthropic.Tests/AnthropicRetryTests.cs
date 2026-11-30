using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicRetryTests
{
    private const string Ok = """{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private const string OkStream = """
        data: {"type":"message_start","message":{"id":"msg_1","model":"claude-haiku-5-5","usage":{"input_tokens":5,"output_tokens":1}}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi there"}}

        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}

        data: {"type":"message_stop"}


        """;

    private static HttpResponseMessage Error(int status, string fixture, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(FixtureFile.ReadText(fixture), Encoding.UTF8, "application/json")
        };
        if (retryAfter is { } wait) response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
        return response;
    }

    private static HttpResponseMessage Json(string body = Ok)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };

    private static (AnthropicChatClient Client, Sequence Handler, List<TimeSpan> Delays) Setup(
        Action<AnthropicOptions>? configure = null, double random = 0.5, ILogger? logger = null, params Func<HttpResponseMessage>[] responses)
    {
        var options = new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5" };
        configure?.Invoke(options);
        var handler = new Sequence(responses);
        var delays = new List<TimeSpan>();
        var env = new AnthropicRetryEnvironment((delay, _) => { delays.Add(delay); return Task.CompletedTask; }, () => random);
        return (new AnthropicChatClient(options, new HttpClient(handler), ownsClient: true, catalog: null, logger, env), handler, delays);
    }

    private static Task<ChatResponse> Ask(AnthropicChatClient client)
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnOverloadedResponseIsRetriedOnceAndTheCountIsReported()
    {
        var (client, handler, delays) = Setup(responses: [() => Error(529, "error.529.overloaded.json"), () => Json()]);
        using var _ = client;

        var response = await Ask(client);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(1, response.AdditionalProperties!["lari.anthropic.retry_count"]);
        Assert.Equal([TimeSpan.FromMilliseconds(500)], delays);
    }

    [Fact]
    public async Task ThreeOverloadsInARowEndWithModelUnavailableAfterExactlyThreeRequests()
    {
        var (client, handler, delays) = Setup(responses: [() => Error(529, "error.529.overloaded.json")]);
        using var _ = client;

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(2, delays.Count);
    }

    [Theory]
    [InlineData(500, "error.500.api.json")]
    [InlineData(504, "error.504.timeout.json")]
    public async Task TransientServerErrorsAreRetried(int status, string fixture)
    {
        var (client, handler, _) = Setup(responses: [() => Error(status, fixture), () => Json()]);
        using var _c = client;

        await Ask(client);

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ARateLimitWaitsForRetryAfterBeforeTheRetry()
    {
        var (client, handler, delays) = Setup(responses: [() => Error(429, "error.429.rate-limit.json", TimeSpan.FromSeconds(3)), () => Json()]);
        using var _ = client;

        await Ask(client);

        Assert.Equal(2, handler.Calls);
        Assert.Equal([TimeSpan.FromSeconds(3)], delays);
    }

    [Fact]
    public async Task ARetryAfterAboveTheCapMakesNoRetryAndKeepsTheValueOnTheError()
    {
        var (client, handler, delays) = Setup(responses: [() => Error(429, "error.429.rate-limit.json", TimeSpan.FromSeconds(120)), () => Json()]);
        using var _ = client;

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.RateLimited, error.Category);
        Assert.Equal(TimeSpan.FromSeconds(120), error.RetryAfter);
        Assert.Equal(1, handler.Calls);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData(429, "error.429.spend-cap.json")]
    [InlineData(400, "error.400.invalid-request.json")]
    [InlineData(400, "error.400.spend-limit.json")]
    [InlineData(401, "error.401.json")]
    [InlineData(402, "error.402.billing.json")]
    [InlineData(404, "error.404.model.json")]
    [InlineData(413, "error.413.json")]
    public async Task NonTransientErrorsAreNeverRetried(int status, string fixture)
    {
        var (client, handler, delays) = Setup(responses: [() => Error(status, fixture), () => Json()]);
        using var _ = client;

        await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(1, handler.Calls);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData(0.0, 0, 0)]
    [InlineData(0.999, 0, 999)]
    [InlineData(0.999, 1, 1998)]
    [InlineData(1.0, 4, 16000)]
    public async Task BackoffIsFullJitterWithinTheExponentialCeiling(double random, int attempt, int expectedMs)
    {
        var (client, _, delays) = Setup(o => o.MaxRetries = 5, random,
            responses: [() => Error(529, "error.529.overloaded.json")]);
        using var _c = client;

        await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(5, delays.Count);
        Assert.Equal(expectedMs, (int)Math.Round(delays[attempt].TotalMilliseconds, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public async Task BackoffNeverExceedsTheConfiguredMaximum()
    {
        var (client, _, delays) = Setup(o => { o.MaxRetries = 5; o.RetryMaxDelayMs = 3000; }, random: 1.0,
            responses: [() => Error(529, "error.529.overloaded.json")]);
        using var _ = client;

        await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.All(delays, delay => Assert.True(delay <= TimeSpan.FromMilliseconds(3000)));
        Assert.Equal(TimeSpan.FromMilliseconds(3000), delays.Last());
    }

    [Fact]
    public async Task ZeroMaxRetriesDisablesAllRetries()
    {
        var (client, handler, delays) = Setup(o => o.MaxRetries = 0, responses: [() => Error(529, "error.529.overloaded.json"), () => Json()]);
        using var _ = client;

        await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(1, handler.Calls);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task AConnectionFailureIsRetried()
    {
        var (client, handler, _) = Setup(responses: [() => throw new HttpRequestException("connection reset"), () => Json()]);
        using var _c = client;

        var response = await Ask(client);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task EveryAttemptSendsAFreshRequestWithTheSameBody()
    {
        var (client, handler, _) = Setup(responses: [() => Error(500, "error.500.api.json"), () => Error(500, "error.500.api.json"), () => Json()]);
        using var _c = client;

        await Ask(client);

        Assert.Equal(3, handler.Bodies.Count);
        Assert.All(handler.Bodies, body => Assert.Equal(handler.Bodies[0], body));
        Assert.Equal(3, handler.Requests.Distinct().Count());
    }

    [Fact]
    public async Task EachRetryIsLoggedWithTheStatusAndRequestId()
    {
        var logger = new ListLogger();
        var (client, _, _) = Setup(logger: logger, responses: [() => Error(529, "error.529.overloaded.json"), () => Json()]);
        using var _ = client;

        await Ask(client);

        Assert.Contains(logger.Messages, m => m.Contains("retry 1/2 after HTTP 529") && m.Contains("req_011CSHoEeqs5C35K2UUqR7Fy"));
    }

    [Fact]
    public async Task CancellingDuringTheBackoffEndsPromptlyWithoutAnotherRequest()
    {
        var options = new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5" };
        var handler = new Sequence([() => Error(529, "error.529.overloaded.json"), () => Json()]);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var waiting = new TaskCompletionSource();
        var env = new AnthropicRetryEnvironment(async (delay, token) =>
        {
            waiting.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, () => 0.5);
        using var client = new AnthropicChatClient(options, new HttpClient(handler), ownsClient: true, catalog: null, logger: null, env);
        var pending = client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token);

        await waiting.Task;
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AStreamWhoseFirstEventIsOverloadedIsRetried()
    {
        var (client, handler, delays) = Setup(responses: [() => Sse(FixtureFile.ReadText("stream.error-first.sse")), () => Sse(OkStream)]);
        using var _ = client;
        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.Equal(2, handler.Calls);
        Assert.Single(delays);
        Assert.Equal("Hi there", string.Concat(updates.Select(u => u.Text)));
        Assert.Equal(1, updates.Last().AdditionalProperties!["lari.anthropic.retry_count"]);
    }

    [Fact]
    public async Task AStreamThatFailsAfterTextWasDeliveredIsNotRetried()
    {
        var (client, handler, delays) = Setup(responses: [() => Sse(FixtureFile.ReadText("stream.error-mid.sse")), () => Sse(OkStream)]);
        using var _ = client;
        var text = new StringBuilder();

        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
                text.Append(update.Text);
        });

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal("Hello", text.ToString());
        Assert.Equal(1, handler.Calls);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task AStreamedHttpErrorBeforeTheStreamStartsIsRetried()
    {
        var (client, handler, _) = Setup(responses: [() => Error(529, "error.529.overloaded.json"), () => Sse(OkStream)]);
        using var _c = client;

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.Equal(2, handler.Calls);
        Assert.Contains(updates, u => u.Text == "Hi there");
    }

    private sealed class Sequence(Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Bodies { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Math.Min(Calls, responses.Length - 1);
            Calls++;
            Requests.Add(request);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return responses[index]();
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
