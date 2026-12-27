using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Error bodies from <c>Fixtures/error.*.json</c>, written from https://platform.claude.com/docs/en/api/errors.</summary>
public sealed class AnthropicErrorMappingTests
{
    private const string RequestId = "req_011CSHoEeqs5C35K2UUqR7Fy";

    public static TheoryData<int, string, LariErrorCategory, bool, string?, string?> Table => new()
    {
        { 400, "error.400.invalid-request.json", LariErrorCategory.InvalidRequest, false, "invalid_request_error", null },
        { 400, "error.400.tool-choice.json", LariErrorCategory.InvalidRequest, false, "invalid_request_error", "forced_tool_choice_unsupported" },
        { 400, "error.400.spend-limit.json", LariErrorCategory.ProviderQuotaExceeded, false, "invalid_request_error", null },
        { 401, "error.401.json", LariErrorCategory.Unauthorized, false, "authentication_error", null },
        { 402, "error.402.billing.json", LariErrorCategory.ProviderQuotaExceeded, false, "billing_error", null },
        { 404, "error.404.model.json", LariErrorCategory.ModelUnavailable, false, "not_found_error", "model_not_found" },
        { 413, "error.413.json", LariErrorCategory.ContextLimitExceeded, false, "request_too_large", null },
        { 429, "error.429.rate-limit.json", LariErrorCategory.RateLimited, true, "rate_limit_error", null },
        { 429, "error.429.spend-cap.json", LariErrorCategory.ProviderQuotaExceeded, false, "rate_limit_error", "enforced_spend_limit_reached" },
        { 500, "error.500.api.json", LariErrorCategory.ModelUnavailable, true, "api_error", null },
        { 504, "error.504.timeout.json", LariErrorCategory.ModelUnavailable, true, "timeout_error", null },
        { 529, "error.529.overloaded.json", LariErrorCategory.ModelUnavailable, true, "overloaded_error", null }
    };

    private static AnthropicChatClient Client(HttpMessageHandler handler, string key = "test-key")
        => new(new AnthropicOptions { ApiKey = key, Model = "claude-haiku-5-5", MaxRetries = 0 }, new HttpClient(handler));

    private static HttpResponseMessage Response(int status, string body, string contentType = "application/json")
        => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private static Task<ChatResponse> Ask(AnthropicChatClient client, string prompt = "Hi")
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, prompt)], cancellationToken: TestContext.Current.CancellationToken);

    [Theory]
    [MemberData(nameof(Table))]
    public async Task MapsEveryDocumentedErrorWithoutExposingTheProviderText(
        int status, string fixture, LariErrorCategory category, bool retryable, string? type, string? code)
    {
        var body = FixtureFile.ReadText(fixture);
        using var client = Client(new FakeHttpMessageHandler(_ => Response(status, body)));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(category, error.Category);
        Assert.Equal(retryable, error.IsRetryable);
        Assert.Equal(status, error.Data["anthropic.http_status"]);
        Assert.Equal(RequestId, error.Data["anthropic.request_id"]);
        Assert.Equal(type, error.Data["anthropic.error_type"]);
        Assert.Equal(code, error.Data["anthropic.error_code"]);
        Assert.NotNull(error.Data["anthropic.error_message"]);
        Assert.StartsWith($"Anthropic API returned HTTP {status} ({type}), request id {RequestId}.", error.Message);
        // Only a rejected request (invalid_request_error) explains itself; an unknown model is named from the request.
        if (code == "model_not_found") Assert.EndsWith("Anthropic does not know the model 'claude-haiku-5-5'.", error.Message);
        else if (category == LariErrorCategory.InvalidRequest) Assert.Contains((string)error.Data["anthropic.error_message"]!, error.Message);
        else Assert.Equal($"Anthropic API returned HTTP {status} ({type}), request id {RequestId}.", error.Message);
    }

    [Theory]
    [InlineData("prompt is too long: 208310 tokens > 200000 maximum")]
    [InlineData("input length and `max_tokens` exceed context limit: 188240 + 21333 > 204798, decrease input length or `max_tokens` and try again")]
    public async Task AnOversizedPromptIsAContextLimitFailureThatKeepsTheProviderText(string message)
    {
        var body = $$$"""{"type":"error","error":{"type":"invalid_request_error","message":"{{{message}}}"},"request_id":"{{{RequestId}}}"}""";
        using var client = Client(new FakeHttpMessageHandler(_ => Response(400, body)));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.ContextLimitExceeded, error.Category);
        Assert.False(error.IsRetryable);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task RateLimitCarriesRetryAfterButTheSpendCapDoesNotBecomeRetryable()
    {
        var plain = Response(429, FixtureFile.ReadText("error.429.rate-limit.json"));
        plain.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        using var client = Client(new FakeHttpMessageHandler(_ => plain));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.RateLimited, error.Category);
        Assert.Equal(TimeSpan.FromSeconds(12), error.RetryAfter);
        Assert.True(error.IsRetryable);
    }

    [Fact]
    public async Task UsesTheRequestIdHeaderWhenTheBodyHasNone()
    {
        var response = Response(500, "upstream exploded");
        response.Headers.Add("request-id", "req_headerOnly01");
        using var client = Client(new FakeHttpMessageHandler(_ => response));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal("req_headerOnly01", error.Data["anthropic.request_id"]);
        Assert.Equal("Anthropic API returned HTTP 500, request id req_headerOnly01.", error.Message);
        Assert.DoesNotContain("exploded", error.Message);
    }

    [Theory]
    [InlineData("not-a-request-id")]
    [InlineData("req_ab")]
    [InlineData("req_has space and <script>")]
    public async Task RequestIdsThatDoNotMatchThePatternAreNotStored(string requestId)
    {
        var body = $$"""{"type":"error","error":{"type":"api_error","message":"x"},"request_id":"{{requestId}}"}""";
        using var client = Client(new FakeHttpMessageHandler(_ => Response(500, body)));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.False(error.Data.Contains("anthropic.request_id"));
        Assert.DoesNotContain("req_", error.Message);
    }

    [Fact]
    public async Task NeverPutsTheKeyThePromptOrTheBodyInTheMessage()
    {
        const string key = "sk-ant-api03-very-secret-key-value";
        var body = $$"""{"type":"error","error":{"type":"invalid_request_error","message":"bad key {{key}} and prompt SECRET-PROMPT-TEXT"},"request_id":"{{RequestId}}"}""";
        using var client = Client(new FakeHttpMessageHandler(_ => Response(400, body)), key);

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client, "SECRET-PROMPT-TEXT"));

        Assert.DoesNotContain(key, error.Message);
        Assert.DoesNotContain("sk-ant-", error.Message);
        Assert.Contains("[redacted]", error.Message);
        Assert.Contains("SECRET-PROMPT-TEXT", (string)error.Data["anthropic.error_message"]!);
    }

    [Fact]
    public async Task ProviderMessagesAreSanitizedAndTruncated()
    {
        var body = $$"""{"type":"error","error":{"type":"api_error","message":"line1\nline2\u0007 {{new string('y', 600)}}"},"request_id":"{{RequestId}}"}""";
        using var client = Client(new FakeHttpMessageHandler(_ => Response(500, body)));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        var message = (string)error.Data["anthropic.error_message"]!;
        Assert.Equal(300, message.Length);
        Assert.DoesNotContain(message, char.IsControl);
        Assert.StartsWith("line1line2", message);
    }

    [Fact]
    public async Task BearerValuesAndFormatCharactersAreRemovedFromTheProviderMessage()
    {
        var body = """{"type":"error","error":{"type":"api_error","message":"auth Bearer abc.DEF-123 failed ‮evil​ text"},"request_id":"req_abcd1234"}""";
        using var client = Client(new FakeHttpMessageHandler(_ => Response(500, body)));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        var message = (string)error.Data["anthropic.error_message"]!;
        Assert.DoesNotContain("abc.DEF-123", message);
        Assert.Contains("Bearer [redacted]", message);
        Assert.DoesNotContain('‮', message);
        Assert.DoesNotContain('​', message);
        Assert.Contains("failed evil text", message);
    }

    [Fact]
    public async Task OnlyTheFirst16KiBOfALargeBodyIsRead()
    {
        var counting = new CountingStream(10_000_000);
        var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StreamContent(counting) };
        using var client = Client(new FakeHttpMessageHandler(_ => response));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal("Anthropic API returned HTTP 500.", error.Message);
        Assert.True(counting.BytesRead is > 0 and <= 16 * 1024 + 8192, $"read {counting.BytesRead} bytes");
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("{ not json")]
    [InlineData("")]
    public async Task NonJsonBodiesKeepTheStatusOnlyMessage(string body)
    {
        using var client = Client(new FakeHttpMessageHandler(_ => Response(502, body, "text/html")));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal("Anthropic API returned HTTP 502.", error.Message);
        Assert.Equal(502, error.Data["anthropic.http_status"]);
        Assert.False(error.Data.Contains("anthropic.error_message"));
    }

    [Theory]
    [InlineData(500, LariErrorCategory.ModelUnavailable)]
    [InlineData(502, LariErrorCategory.ModelUnavailable)]
    [InlineData(503, LariErrorCategory.ModelUnavailable)]
    [InlineData(408, LariErrorCategory.ModelUnavailable)]
    [InlineData(501, LariErrorCategory.ProviderError)]
    [InlineData(505, LariErrorCategory.ProviderError)]
    [InlineData(405, LariErrorCategory.ProviderError)]
    public async Task StatusOnlyErrorsFollowTheTable(int status, LariErrorCategory category)
    {
        using var client = Client(new FakeHttpMessageHandler(_ => Response(status, "")));

        var error = await Assert.ThrowsAsync<LariException>(() => Ask(client));

        Assert.Equal(category, error.Category);
    }

    [Fact]
    public async Task AnErrorEventAsTheFirstEventCarriesTheMappedCategoryAndRequestId()
    {
        using var client = Client(new FakeHttpMessageHandler(_ => Response(200, FixtureFile.ReadText("stream.error-first.sse"), "text/event-stream")));

        var error = await Assert.ThrowsAsync<LariException>(() => Drain(client));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.True(error.IsRetryable);
        Assert.Equal(RequestId, error.Data["anthropic.request_id"]);
        Assert.Equal("overloaded_error", error.Data["anthropic.error_type"]);
        Assert.False(error.Data.Contains("anthropic.http_status"));
        Assert.Equal($"Anthropic returned a stream error (overloaded_error), request id {RequestId}.", error.Message);
    }

    [Fact]
    public async Task AnErrorEventAfterPartialTextEndsTheEnumerationWithTheMappedException()
    {
        using var client = Client(new FakeHttpMessageHandler(_ => Response(200, FixtureFile.ReadText("stream.error-mid.sse"), "text/event-stream")));
        var text = new StringBuilder();

        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
                text.Append(update.Text);
        });

        Assert.Equal("Hello", text.ToString());
        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Equal(RequestId, error.Data["anthropic.request_id"]);
    }

    [Theory]
    [InlineData("rate_limit_error", null, LariErrorCategory.RateLimited)]
    [InlineData("rate_limit_error", "enforced_spend_limit_reached", LariErrorCategory.ProviderQuotaExceeded)]
    [InlineData("api_error", null, LariErrorCategory.ModelUnavailable)]
    [InlineData("timeout_error", null, LariErrorCategory.ModelUnavailable)]
    [InlineData("invalid_request_error", null, LariErrorCategory.InvalidRequest)]
    [InlineData("authentication_error", null, LariErrorCategory.Unauthorized)]
    [InlineData("permission_error", null, LariErrorCategory.Unauthorized)]
    [InlineData("billing_error", null, LariErrorCategory.ProviderQuotaExceeded)]
    [InlineData("something_new", null, LariErrorCategory.ProviderError)]
    public async Task AnErrorEventInTheMiddleOfAToolUseBlockUsesTheStreamTypeTable(string type, string? code, LariErrorCategory category)
    {
        var details = code is null ? string.Empty : $$""","details":{"error_code":"{{code}}"}""";
        var stream = """
            data: {"type":"message_start","message":{"id":"msg_1","model":"claude-haiku-5-5","usage":{"input_tokens":5,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tool_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"q\":"}}

            data: {"type":"error","error":{"type":"__TYPE__","message":"boom"__DETAILS__ },"request_id":"__REQ__"}


            """.Replace("__TYPE__", type).Replace("__DETAILS__", details).Replace("__REQ__", RequestId);
        using var client = Client(new FakeHttpMessageHandler(_ => Response(200, stream, "text/event-stream")));

        var error = await Assert.ThrowsAsync<LariException>(() => Drain(client));

        Assert.Equal(category, error.Category);
        Assert.Equal(RequestId, error.Data["anthropic.request_id"]);
    }

    [Fact]
    public async Task CancellingBeforeTheHeadersArriveIsACancellationNotAProviderError()
    {
        var blocking = new BlockingHandler();
        using var blockedClient = Client(blocking);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = blockedClient.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task CancellingWhileTheErrorBodyIsReadIsACancellationNotAProviderError()
    {
        var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StreamContent(new HangingStream()) };
        using var client = Client(new FakeHttpMessageHandler(_ => response));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private static async Task Drain(AnthropicChatClient client)
    {
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            _ = update;
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class CountingStream(long length) : HangingStream
    {
        public long BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = (int)Math.Min(buffer.Length, length - BytesRead);
            buffer.Span[..count].Fill((byte)'x');
            BytesRead += count;
            return new ValueTask<int>(count);
        }
    }
}
