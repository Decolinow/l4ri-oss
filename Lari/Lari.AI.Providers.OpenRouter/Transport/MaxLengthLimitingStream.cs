using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Providers.OpenRouter.Transport;

/// <summary>
/// Wraps a stream and throws once more than <c>maxBytes</c> have been read
/// from it. Used around a streaming chat response so a misbehaving or
/// malicious upstream sending an unterminated line (no newline) can't grow
/// <see cref="StreamReader.ReadLineAsync(CancellationToken)"/>'s internal
/// buffer without bound — <see cref="StreamReader"/> has no built-in
/// per-line length cap, so the only reliable place to enforce one is at the
/// byte source it reads from.
/// </summary>
internal sealed class MaxLengthLimitingStream : Stream
{
    private readonly Stream _inner;
    private readonly long _maxBytes;
    private long _totalBytesRead;

    public MaxLengthLimitingStream(Stream inner, long maxBytes)
    {
        _inner = inner;
        _maxBytes = maxBytes;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Track(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken);
        Track(read);
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();

    private void Track(int bytesRead)
    {
        _totalBytesRead += bytesRead;
        if (_totalBytesRead > _maxBytes)
        {
            throw new LariException(
                LariErrorCategory.InternalError,
                $"The streaming response exceeded the maximum allowed size ({_maxBytes} bytes).");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync();
        await base.DisposeAsync();
    }
}
