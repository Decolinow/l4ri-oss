using Lari.AI.Core.Shared.Http;
using Xunit;

namespace Lari.AI.Core.Tests.Shared.Http;

public class BoundedBodyReaderTests
{
    [Fact]
    public async Task ABodyWithinTheLimitIsReadWhole()
    {
        var content = new ByteArrayContent([1, 2, 3, 4]);

        var bytes = await BoundedBodyReader.TryReadAsync(content, 4, TestContext.Current.CancellationToken);

        Assert.Equal<byte>([1, 2, 3, 4], bytes!);
    }

    [Fact]
    public async Task ADeclaredLengthAboveTheLimitIsRefusedWithoutReading()
    {
        var content = new ByteArrayContent(new byte[10]);

        Assert.Null(await BoundedBodyReader.TryReadAsync(content, 9, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnUndeclaredLengthIsEnforcedOnTheStreamedBytes()
    {
        var content = new StreamContent(new UndeclaredLengthStream(200_000));

        Assert.Null(await BoundedBodyReader.TryReadAsync(content, 100_000, TestContext.Current.CancellationToken));
    }

    private sealed class UndeclaredLengthStream(int length) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, length - _position);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
