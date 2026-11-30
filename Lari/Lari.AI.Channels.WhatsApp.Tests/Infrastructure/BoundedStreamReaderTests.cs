using System.Text;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class BoundedStreamReaderTests
{
    [Fact]
    public async Task ReadUpToAsync_WithinLimit_ReturnsAllBytes()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("hello"));

        var bytes = await BoundedStreamReader.ReadUpToAsync(stream, 16, TestContext.Current.CancellationToken);

        Assert.NotNull(bytes);
        Assert.Equal("hello", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task ReadUpToAsync_ExactlyAtLimit_IsAccepted()
    {
        await using var stream = new MemoryStream(new byte[16]);

        var bytes = await BoundedStreamReader.ReadUpToAsync(stream, 16, TestContext.Current.CancellationToken);

        Assert.NotNull(bytes);
        Assert.Equal(16, bytes.Length);
    }

    [Fact]
    public async Task ReadUpToAsync_OverLimitFromAnEndlessBody_ReturnsNullAfterAtMostOneByteOverTheLimit()
    {
        // An unbounded body must not be drained: the reader gives up one byte past the limit.
        var stream = new EndlessStream();

        var bytes = await BoundedStreamReader.ReadUpToAsync(stream, 16, TestContext.Current.CancellationToken);

        Assert.Null(bytes);
        Assert.True(stream.BytesProduced <= 17, $"The reader consumed {stream.BytesProduced} bytes for a 16-byte limit.");
    }

    private sealed class EndlessStream : Stream
    {
        public long BytesProduced { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            buffer.Fill((byte)'x');
            BytesProduced += buffer.Length;
            return buffer.Length;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
