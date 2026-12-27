using System.Net;
using System.Text;
using System.Threading.Channels;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// Partial usage on failure and cancellation, stop details, unknown blocks, truncated tool calls and the idle
/// timeout. Streams follow https://platform.claude.com/docs/en/build-with-claude/streaming.
/// </summary>
public sealed class AnthropicStreamingFailureTests
{
    private const string Start = """
        data: {"type":"message_start","message":{"id":"msg_01Aq9w938a90dw8q","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":25,"cache_creation_input_tokens":0,"cache_read_input_tokens":100,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}


        """;

    private static AnthropicChatClient Client(HttpMessageHandler handler, Action<AnthropicOptions>? configure = null, ILogger? logger = null, TimeProvider? time = null)
    {
        var options = new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5", MaxRetries = 0 };
        configure?.Invoke(options);
        return new AnthropicChatClient(options, new HttpClient(handler), ownsClient: true, catalog: null, logger,
            new AnthropicRetryEnvironment(time: time));
    }

    private static IAsyncEnumerable<ChatResponseUpdate> Stream(AnthropicChatClient client, CancellationToken token = default)
        => client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: token == default ? TestContext.Current.CancellationToken : token);

    private static FakeHttpMessageHandler Sse(string body)
        => new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });

    private static async Task<(List<ChatResponseUpdate> Updates, Exception? Error)> Collect(AnthropicChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        try
        {
            await foreach (var update in Stream(client)) updates.Add(update);
            return (updates, null);
        }
        catch (Exception ex)
        {
            return (updates, ex);
        }
    }

    [Fact]
    public async Task AnErrorEventAfterPartialTextYieldsThePartialUsageThenThrows()
    {
        using var client = Client(Sse(FixtureFile.ReadText("stream.error-mid.sse")));

        var (updates, error) = await Collect(client);

        var failure = Assert.IsType<LariException>(error);
        Assert.Equal(LariErrorCategory.ModelUnavailable, failure.Category);
        var usageUpdate = updates.Last();
        var usage = Assert.Single(usageUpdate.Contents.OfType<UsageContent>());
        Assert.Equal(25, usage.Details.InputTokenCount);
        Assert.Equal(100, usage.Details.CachedInputTokenCount);
        Assert.Equal(1, usage.Details.OutputTokenCount);
        Assert.Equal(true, usageUpdate.AdditionalProperties!["lari.usage.partial"]);
        Assert.Equal(true, usage.AdditionalProperties!["lari.usage.partial"]);
        Assert.Contains(updates, u => u.Text == "Hello");
    }

    [Fact]
    public async Task ATruncatedStreamYieldsThePartialUsageThenTheProviderError()
    {
        using var client = Client(Sse(Start));

        var (updates, error) = await Collect(client);

        Assert.Equal(LariErrorCategory.ProviderError, Assert.IsType<LariException>(error).Category);
        Assert.Equal(true, updates.Last().AdditionalProperties!["lari.usage.partial"]);
    }

    [Fact]
    public async Task CancellingAfterTheFirstTextDeltaYieldsThePartialUsageThenTheCancellation()
    {
        var stream = new FeedStream(Start);
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var updates = new List<ChatResponseUpdate>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: cts.Token))
            {
                updates.Add(update);
                if (update.Text == "Hello") cts.Cancel();
            }
        });

        var last = updates.Last();
        Assert.Equal(25, last.Contents.OfType<UsageContent>().Single().Details.InputTokenCount);
        Assert.Equal(true, last.AdditionalProperties!["lari.usage.partial"]);
    }

    [Fact]
    public async Task ACompleteStreamKeepsItsUsageWithoutThePartialMarker()
    {
        using var client = Client(Sse(Start + """
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":7}}

            data: {"type":"message_stop"}


            """));

        var (updates, error) = await Collect(client);

        Assert.Null(error);
        var usageUpdate = updates.Last();
        Assert.Equal(7, usageUpdate.Contents.OfType<UsageContent>().Single().Details.OutputTokenCount);
        Assert.Null(usageUpdate.AdditionalProperties);
    }

    [Fact]
    public async Task NonStreamingUnknownBlocksAreSkippedWithAPropertyAndOneWarning()
    {
        var logger = new ListLogger();
        var blockType = "future_block_" + Guid.NewGuid().ToString("N")[..8];
        var body = """
            {"id":"m","type":"message","role":"assistant","model":"claude-haiku-5-5","stop_reason":"end_turn","stop_sequence":null,
             "content":[{"type":"text","text":"before"},{"type":"__BLOCK__","payload":{"x":1}},{"type":"text","text":" after"}],
             "usage":{"input_tokens":1,"output_tokens":1}}
            """.Replace("__BLOCK__", blockType);
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }), logger: logger);

        var first = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("before after", first.Text);
        Assert.Equal(blockType, first.AdditionalProperties!["lari.anthropic.skipped_blocks"]);
        Assert.Single(logger.Messages, m => m.Contains(blockType));
    }

    [Fact]
    public async Task StreamingSkipsUnknownBlocksAndTheirDeltas()
    {
        var blockType = "future_block_" + Guid.NewGuid().ToString("N")[..8];
        using var client = Client(Sse("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":1,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"__BLOCK__","id":"x"}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"q\":1}"}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"ok"}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

            data: {"type":"message_stop"}


            """.Replace("__BLOCK__", blockType)));

        var (updates, error) = await Collect(client);

        Assert.Null(error);
        Assert.Equal("ok", string.Concat(updates.Select(u => u.Text)));
        Assert.Equal(blockType, updates.Last().AdditionalProperties!["lari.anthropic.skipped_blocks"]);
    }

    [Theory]
    [InlineData("max_tokens", true)]
    [InlineData("model_context_window_exceeded", true)]
    [InlineData("max_tokens", false)]
    public async Task AToolCallCutOffByTheOutputCeilingIsReportedAsTruncation(string stopReason, bool blockClosed)
    {
        var stop = blockClosed ? "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" : string.Empty;
        using var client = Client(Sse(("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":1,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"query\":\"abc"}}


            """ + stop + """
            data: {"type":"message_delta","delta":{"stop_reason":"__STOP__","stop_sequence":null},"usage":{"output_tokens":4096}}

            data: {"type":"message_stop"}


            """).Replace("__STOP__", stopReason)));

        var (updates, error) = await Collect(client);

        Assert.Null(error);
        Assert.Empty(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
        Assert.Equal(ChatFinishReason.Length, updates.Single(u => u.FinishReason is not null).FinishReason);
        Assert.Equal("lookup", updates.Last().AdditionalProperties!["lari.anthropic.truncated_tool_call"]);
    }

    [Fact]
    public async Task ACompleteToolBlockWithInvalidJsonStaysAProviderError()
    {
        using var client = Client(Sse("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":1,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{not json"}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":3}}

            data: {"type":"message_stop"}


            """));

        var (updates, error) = await Collect(client);

        Assert.Equal(LariErrorCategory.ProviderError, Assert.IsType<LariException>(error).Category);
        Assert.Empty(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
    }

    [Fact]
    public async Task AStreamedRefusalMapsToContentFilterWithTheSanitizedStopDetails()
    {
        using var client = Client(Sse("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":1,"output_tokens":1}}}

            data: {"type":"message_delta","delta":{"stop_reason":"refusal","stop_sequence":null,"stop_details":{"type":"refusal","category":"cyber\u0007_harm","explanation":"not shown"}},"usage":{"output_tokens":1}}

            data: {"type":"message_stop"}


            """));

        var (updates, error) = await Collect(client);

        Assert.Null(error);
        Assert.Equal(ChatFinishReason.ContentFilter, updates.Single(u => u.FinishReason is not null).FinishReason);
        Assert.Equal("cyber_harm", updates.Last().AdditionalProperties!["lari.anthropic.stop_details"]);
    }

    [Fact]
    public async Task AStreamedRefusalWithAToolCallStillOpenRunsNoTool()
    {
        using var client = Client(Sse("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-haiku-5-5","usage":{"input_tokens":1,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"lookup","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"query\":\"abc"}}

            data: {"type":"message_delta","delta":{"stop_reason":"refusal","stop_sequence":null},"usage":{"output_tokens":4}}

            data: {"type":"message_stop"}


            """));

        var (updates, error) = await Collect(client);

        Assert.Null(error);
        Assert.Empty(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
        Assert.Equal(ChatFinishReason.ContentFilter, updates.Single(u => u.FinishReason is not null).FinishReason);
    }

    [Fact]
    public async Task ANonStreamingRefusalCarriesTheStopDetails()
    {
        var body = """
            {"id":"m","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":"refusal","stop_sequence":null,
             "stop_details":{"type":"refusal","category":"cyber"},"usage":{"input_tokens":1,"output_tokens":0}}
            """;
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        Assert.Equal("cyber", response.AdditionalProperties!["lari.anthropic.stop_details"]);
    }

    [Fact]
    public async Task AnIdleStreamEndsWithTheIdleTimeoutCodeAndThePartialUsage()
    {
        var time = new ManualTimeProvider();
        var stream = new FeedStream(Start);
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }),
            o => o.StreamIdleTimeoutSeconds = 2, time: time);
        var collecting = Collect(client);

        await stream.Blocked;
        time.Advance(TimeSpan.FromSeconds(3));
        var (updates, error) = await collecting;

        var failure = Assert.IsType<LariException>(error);
        Assert.Equal(LariErrorCategory.ModelUnavailable, failure.Category);
        Assert.Equal("stream_idle_timeout", failure.Data["anthropic.error_code"]);
        Assert.Equal(true, updates.Last().AdditionalProperties!["lari.usage.partial"]);
    }

    [Fact]
    public async Task PingEventsKeepAnOtherwiseIdleStreamAlive()
    {
        var time = new ManualTimeProvider();
        var stream = new FeedStream(Start);
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }),
            o => o.StreamIdleTimeoutSeconds = 2, time: time);
        var collecting = Collect(client);

        await stream.Blocked;
        for (var i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1.5));
            var drained = stream.ArmBlocked();
            stream.Push("event: ping\ndata: {\"type\": \"ping\"}\n\n");
            // Wait until the client has read the ping, not for a fixed time: under load 100 ms is not enough.
            await drained.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        stream.Push("""
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

            data: {"type":"message_stop"}


            """);
        var (_, error) = await collecting;

        Assert.Null(error);
    }

    [Fact]
    public async Task ZeroDisablesTheIdleTimeout()
    {
        var time = new ManualTimeProvider();
        var stream = new FeedStream(Start);
        using var client = Client(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }),
            o => o.StreamIdleTimeoutSeconds = 0, time: time);
        var collecting = Collect(client);

        await stream.Blocked;
        time.Advance(TimeSpan.FromHours(1));
        stream.Push("""
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

            data: {"type":"message_stop"}


            """);
        var (_, error) = await collecting;

        Assert.Null(error);
    }

    /// <summary>An SSE body that is fed by the test and blocks when nothing is available.</summary>
    private sealed class FeedStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[] _current = [];
        private int _offset;

        public FeedStream(string initial) => Push(initial);

        public Task Blocked => _blocked.Task;

        /// <summary>Returns a task that completes when the reader has consumed everything pushed so far and waits again.</summary>
        public Task ArmBlocked()
        {
            _blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _blocked.Task;
        }

        public void Push(string text) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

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
            if (_offset >= _current.Length)
            {
                if (!_chunks.Reader.TryRead(out var next))
                {
                    _blocked.TrySetResult();
                    next = await _chunks.Reader.ReadAsync(cancellationToken);
                }
                _current = next;
                _offset = 0;
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_timers) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            ManualTimer[] due;
            lock (_timers) due = _timers.Where(t => t.Due is { } d && d <= _now).ToArray();
            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                return true;
            }

            public void Fire()
            {
                Due = null;
                callback(state);
            }

            public void Dispose() => Due = null;
            public ValueTask DisposeAsync() { Due = null; return ValueTask.CompletedTask; }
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
