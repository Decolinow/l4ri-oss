using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Chat;

/// <summary>
/// Reasoning/thinking mapping for <see cref="ZAIChatClient"/>: GLM's
/// OpenAI-compatible API reports thinking text via "reasoning_content"
/// (not OpenRouter's "reasoning"), and enables it via a "thinking" request
/// flag rather than an effort level. No network.
/// </summary>
public sealed class ZAIChatClientTests
{
    [Fact]
    public async Task GetStreamingResponseAsync_MapsReasoningContentDeltasToTextReasoningContent()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"Weighing \"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"options.\"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"The answer.\"}}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var reasoningText = string.Concat(
            updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>().Select(r => r.Text)));
        Assert.Equal("Weighing options.", reasoningText);

        var answerText = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("The answer.", answerText);
    }

    [Fact]
    public async Task GetResponseAsync_MapsReasoningContentOnTheCompletionMessage()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "glm-4.6",
                  "choices": [
                    {
                      "index": 0,
                      "message": { "role": "assistant", "content": "Oi", "reasoning_content": "Thinking it through." },
                      "finish_reason": "stop"
                    }
                  ]
                }
                """)));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        var reasoning = Assert.Single(response.Messages.First().Contents.OfType<TextReasoningContent>());
        Assert.Equal("Thinking it through.", reasoning.Text);
    }

    [Fact]
    public async Task GetResponseAsync_WhenReasoningIsRequested_EnablesThinkingInRequestBody()
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "glm-4.6",
                  "choices": [{ "index": 0, "message": { "role": "assistant", "content": "Oi" }, "finish_reason": "stop" }]
                }
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium } },
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        Assert.Equal("enabled", json.RootElement.GetProperty("thinking").GetProperty("type").GetString());
    }

    [Fact]
    public async Task GetResponseAsync_WhenReasoningIsNotRequested_OmitsThinkingFromRequestBody()
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "response-1",
                  "model": "glm-4.6",
                  "choices": [{ "index": 0, "message": { "role": "assistant", "content": "Oi" }, "finish_reason": "stop" }]
                }
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        Assert.False(json.RootElement.TryGetProperty("thinking", out _));
    }

    [Theory]
    [InlineData("default", "auto", "")]
    [InlineData("none", "none", "")]
    [InlineData("required-any", "required", "")]
    [InlineData("required-specific", "function", "delegate_to_support_assistant")]
    public async Task GetResponseAsync_MapsToolModeToZaiToolChoice(
        string mode,
        string expectedChoice,
        string requiredFunctionName)
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {"id":"response-1","model":"glm-4.6","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}
                """);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Use a tool")],
            new ChatOptions
            {
                Tools = [new StaticSchemaFunction(
                    "delegate_to_support_assistant",
                    "Delegates a task.",
                    JsonDocument.Parse("{\"type\":\"object\"}").RootElement)],
                ToolMode = mode switch
                {
                    "none" => new NoneChatToolMode(),
                    "required-any" => new RequiredChatToolMode(null),
                    "required-specific" => new RequiredChatToolMode(requiredFunctionName),
                    _ => null
                }
            },
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(requestBody!);
        var choice = json.RootElement.GetProperty("tool_choice");
        if (expectedChoice == "function")
        {
            Assert.Equal("function", choice.GetProperty("type").GetString());
            Assert.Equal(requiredFunctionName, choice.GetProperty("function").GetProperty("name").GetString());
        }
        else
        {
            Assert.Equal(expectedChoice, choice.GetString());
        }
    }

    private static HttpResponseMessage JsonResponse(
        HttpStatusCode statusCode,
        string body) =>
        new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed class StaticSchemaFunction : AIFunction
    {
        private readonly JsonElement _schema;

        public StaticSchemaFunction(string name, string description, JsonElement schema)
        {
            Name = name;
            Description = description;
            _schema = schema;
        }

        public override string Name { get; }

        public override string Description { get; }

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>("ok");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_YieldsFirstChunkBeforeResponseBodyCompletes()
    {
        const string firstChunk =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"first\"}}]}\n\n";
        const string remainingChunks =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\" second\"}}]}\n\n" +
            "data: [DONE]\n\n";
        using var content = new GatedSseContent(firstChunk, remainingChunks);
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        await using var enumerator = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken).GetAsyncEnumerator(
                TestContext.Current.CancellationToken);
        var moveNext = enumerator.MoveNextAsync().AsTask();

        try
        {
            var completed = await Task.WhenAny(
                moveNext,
                Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
            Assert.Same(moveNext, completed);
            Assert.True(await moveNext);
            Assert.Equal(
                "first",
                string.Concat(enumerator.Current.Contents.OfType<TextContent>().Select(t => t.Text)));
        }
        finally
        {
            content.Release();
            try
            {
                await moveNext.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            catch
            {
                // Preserve the original assertion if a deliberately gated test stream fails.
            }
        }
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenProviderSendsMidStreamErrorObject_ThrowsTypedError()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Ol\"}}]}\n\n" +
            "data: {\"error\":{\"code\":\"1302\",\"message\":\"Rate limit reached mid-stream\"}}\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ProviderError, exception.Category);
        Assert.Contains("Rate limit reached mid-stream", exception.Message);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenCancelledMidBody_ThrowsOperationCanceledException()
    {
        const string firstChunk =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"first\"}}]}\n\n";
        using var content = new GatedSseContent(firstChunk, string.Empty);
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await using var enumerator = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        content.Release();
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenBodyEndsWithoutDoneMarker_ThrowsIncompleteStreamError()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Partial\"}}]}\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        var exception = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ProviderError, exception.Category);
        Assert.Contains("[DONE]", exception.Message);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenStreamCompletesWithFinishReasonAndDone_ReportsStopReason()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"}}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" },
            httpClient);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal(ChatFinishReason.Stop, updates.Last().FinishReason);
        Assert.Equal("Done", string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text))));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"1261","message":"Prompt too long"}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"1261","message":"Prompt exceeds max length"}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"1210","message":"tokens in request more than max tokens allowed"}}""", LariErrorCategory.ContextLimitExceeded)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"1210","message":"Invalid API parameter, please check the documentation."}}""", LariErrorCategory.InvalidRequest)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"code":"1302","message":"Rate limit reached for requests"}}""", LariErrorCategory.RateLimited)]
    public async Task GetResponseAsync_ClassifiesContextOverflowAnswers(HttpStatusCode status, string body, LariErrorCategory expected)
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://zai.test/api/paas/v4/") };
        using var client = new ZAIChatClient(new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" }, httpClient);

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(expected, error.Category);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_AFullContextWindowFinishReasonIsReportedAsCutOff()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"glm-4.6\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Half an ans\"},\"finish_reason\":\"model_context_window_exceeded\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") }));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://zai.test/api/paas/v4/") };
        using var client = new ZAIChatClient(new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" }, httpClient);

        var reasons = new List<ChatFinishReason?>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")], cancellationToken: TestContext.Current.CancellationToken))
        {
            reasons.Add(update.FinishReason);
        }

        Assert.Contains(ChatFinishReason.Length, reasons);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responseFactory)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responseFactory(request);
    }

    /// <summary>
    /// Serves <paramref name="firstChunk"/> immediately and holds the rest of the body
    /// until <see cref="Release"/> is called, so tests can observe what is yielded early.
    /// </summary>
    private sealed class GatedSseContent(string firstChunk, string remainingChunks) : HttpContent
    {
        private readonly byte[] _firstChunk = Encoding.UTF8.GetBytes(firstChunk);
        private readonly byte[] _remainingChunks = Encoding.UTF8.GetBytes(remainingChunks);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new GatedSseStream(_firstChunk, _remainingChunks, _release.Task));

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class GatedSseStream(
        byte[] firstChunk,
        byte[] remainingChunks,
        Task releaseTask) : Stream
    {
        private readonly byte[] _firstChunk = firstChunk;
        private readonly byte[] _remainingChunks = remainingChunks;
        private readonly Task _releaseTask = releaseTask;
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _firstChunk.Length + _remainingChunks.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position == 0)
            {
                var count = Math.Min(buffer.Length, _firstChunk.Length);
                _firstChunk.AsMemory(0, count).CopyTo(buffer);
                _position = count;
                return count;
            }

            await _releaseTask.WaitAsync(cancellationToken);
            if (_position >= _firstChunk.Length + _remainingChunks.Length)
            {
                return 0;
            }

            var remainingPosition = _position - _firstChunk.Length;
            var remainingCount = Math.Min(buffer.Length, _remainingChunks.Length - remainingPosition);
            _remainingChunks.AsMemory(remainingPosition, remainingCount).CopyTo(buffer);
            _position += remainingCount;
            return remainingCount;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
