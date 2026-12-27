using System.Net;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Chat;

/// <summary>Answers that are cut off, failed or cannot be read must never look like a normal answer. No network.</summary>
public sealed class ZAIIncompleteAnswerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolArgumentsCutByTheOutputLimitDropTheCall(bool stream)
    {
        using var client = Client(Answer(stream, """{"q":""", "length"));

        var response = await Ask(client, stream);

        Assert.Empty(response.Messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>()));
        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableToolArgumentsFailTheCallInsteadOfRunningWithoutArguments(bool stream)
    {
        using var client = Client(Answer(stream, """{"q":""", "tool_calls"));

        var failure = await Assert.ThrowsAsync<LariException>(() => Ask(client, stream));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANetworkErrorFinishReasonIsAFailure(bool stream)
    {
        using var client = Client(Answer(stream, arguments: null, "network_error"));

        var failure = await Assert.ThrowsAsync<LariException>(() => Ask(client, stream));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASensitiveFinishReasonIsAContentFilter(bool stream)
    {
        using var client = Client(Answer(stream, arguments: null, "sensitive"));

        var response = await Ask(client, stream);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
    }

    [Fact]
    public async Task AnAttachmentIsRefusedInsteadOfBeingLeftOut()
    {
        using var client = Client(Answer(stream: false, arguments: null, "stop"));

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(new byte[] { 1 }, "image/png")])],
            cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new UriContent("https://example.test/a.png", "image/png")])],
            cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AStreamThatStopsSendingIsAbandonedAfterTheIdleLimit()
    {
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm", StreamIdleTimeoutSeconds = 1 },
            new HttpClient(new Responding(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) })));
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(20));

        var failure = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: guard.Token))
            {
            }
        });

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
        Assert.Contains("idle", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AHugeErrorBodyIsNotReadToTheEnd()
    {
        var body = new CountingStream(20_000_000);
        using var client = new ZAIChatClient(
            new ZAIOptions { ApiKey = "test-key", Model = "glm", MaxRetries = 0 },
            new HttpClient(new Responding(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(body) })));

        await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.InRange(body.BytesRead, 1, 1_000_000);
    }

    private static ZAIChatClient Client(string body)
        => new(
            new ZAIOptions { ApiKey = "test-key", Model = "glm" },
            new HttpClient(new Responding(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) })));

    private static async Task<ChatResponse> Ask(ZAIChatClient client, bool stream)
    {
        ChatMessage[] messages = [new(ChatRole.User, "hi")];
        if (!stream)
        {
            return await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        }

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    private static string Answer(bool stream, string? arguments, string finishReason)
    {
        var calls = arguments is null
            ? string.Empty
            : ",\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"write\",\"arguments\":"
              + System.Text.Json.JsonSerializer.Serialize(arguments) + "}}]";
        return stream
            ? "data: {\"id\":\"r\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"partial\"" + calls + "},\"finish_reason\":\"" + finishReason + "\"}]}\n\ndata: [DONE]\n\n"
            : "{\"id\":\"r\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"partial\"" + calls + "},\"finish_reason\":\"" + finishReason + "\"}]}";
    }

    private sealed class Responding(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response());
    }

    private class CountingStream(long length) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - BytesRead);
            Array.Fill(buffer, (byte)'x', offset, read);
            BytesRead += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StalledStream() : CountingStream(0)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
