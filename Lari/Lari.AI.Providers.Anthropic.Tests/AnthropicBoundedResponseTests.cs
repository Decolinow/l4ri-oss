using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>A response that does not end its line, or a model list without an end, is refused before it is held whole.</summary>
public sealed class AnthropicBoundedResponseTests
{
    private static AnthropicChatClient Client(Func<HttpContent> content)
        => new(new AnthropicOptions { ApiKey = "k", Model = "claude-haiku-5-5", MaxRetries = 0 }, new HttpClient(new Handler(content)));

    [Fact]
    public async Task AStreamLineWithoutAnEndStopsBeingReadAtTheLimit()
    {
        var body = new RepeatingStream("data: ", (byte)'a', 20_000_000);
        using var client = Client(() => Content(body, "text/event-stream"));

        await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.InRange(body.BytesRead, 1_000_000, 3_000_000);
    }

    [Fact]
    public async Task AModelListOverTheLimitIsRefused()
    {
        var body = new RepeatingStream("""{"data":[],"has_more":false,"padding":" """.TrimEnd(), (byte)'a', 60_000_000);
        using var client = Client(() => Content(body, "application/json"));

        var failure = await Assert.ThrowsAsync<LariException>(() => client.ListModelsAsync(TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
        Assert.Contains("too large", failure.Message);
        Assert.InRange(body.BytesRead, 0, 20_000_000);
    }

    private static StreamContent Content(Stream body, string mediaType)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return content;
    }

    private sealed class Handler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    /// <summary>A prefix followed by one repeated byte, counting what was taken from it; its length is not declared.</summary>
    private sealed class RepeatingStream(string prefix, byte filler, long total) : Stream
    {
        private readonly byte[] _prefix = System.Text.Encoding.UTF8.GetBytes(prefix);

        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Min(buffer.Length, total - BytesRead);
            for (var i = 0; i < count; i++)
            {
                var at = BytesRead + i;
                buffer[i] = at < _prefix.Length ? _prefix[at] : filler;
            }

            BytesRead += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
