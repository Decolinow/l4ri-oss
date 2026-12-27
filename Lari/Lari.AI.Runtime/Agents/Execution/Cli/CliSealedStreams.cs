using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

// The chunked sealed format: the magic, an 8 byte random nonce prefix, then chunks of [16 byte tag][ciphertext]. Every chunk
// but the last holds exactly ChunkSize plaintext bytes. The nonce of a chunk is the prefix and its index; the associated data
// is the session id, the index and a last-chunk flag.
internal static class CliSealedFormat
{
    public const int ChunkSize = 64 * 1024;
    public const int TagSize = 16;
    public const int PrefixSize = 8;

    public static void Describe(Span<byte> nonce, Span<byte> associated, ReadOnlySpan<byte> prefix, Guid id, long index, bool last)
    {
        var chunk = checked((uint)index);
        prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[PrefixSize..], chunk);
        id.TryWriteBytes(associated);
        BinaryPrimitives.WriteUInt32BigEndian(associated[16..], chunk);
        associated[20] = last ? (byte)1 : (byte)0;
    }
}

// Write-only, forward-only: what is written is encrypted to the target chunk by chunk. Complete() writes the last chunk; a
// stream disposed without it leaves a file that does not authenticate.
internal sealed class CliSealingStream : Stream
{
    private readonly Stream _target;
    private readonly AesGcm _gcm;
    private readonly Guid _id;
    private readonly byte[] _prefix = RandomNumberGenerator.GetBytes(CliSealedFormat.PrefixSize);
    private readonly byte[] _plain = new byte[CliSealedFormat.ChunkSize];
    private readonly byte[] _cipher = new byte[CliSealedFormat.ChunkSize];
    private int _count;
    private long _index;

    public CliSealingStream(Stream target, byte[] key, Guid id)
    {
        _target = target;
        _id = id;
        _gcm = new AesGcm(key, CliSealedFormat.TagSize);
        target.Write(CliSealedArchiveStream.Magic);
        target.Write(_prefix);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            // A full chunk is written only when more follows, so that the last chunk is the one Complete() writes.
            if (_count == _plain.Length) WriteChunk(last: false);
            var take = Math.Min(buffer.Length, _plain.Length - _count);
            buffer[..take].CopyTo(_plain.AsSpan(_count));
            _count += take;
            buffer = buffer[take..];
        }
    }

    public void Complete() => WriteChunk(last: true);

    private void WriteChunk(bool last)
    {
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> associated = stackalloc byte[21];
        Span<byte> tag = stackalloc byte[CliSealedFormat.TagSize];
        CliSealedFormat.Describe(nonce, associated, _prefix, _id, _index++, last);
        _gcm.Encrypt(nonce, _plain.AsSpan(0, _count), _cipher.AsSpan(0, _count), tag, associated);
        _target.Write(tag);
        _target.Write(_cipher, 0, _count);
        _count = 0;
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gcm.Dispose();
        base.Dispose(disposing);
    }
}

// Read-only, seekable plaintext view of a chunked sealed file, holding one decrypted chunk at a time, so a zip archive can be
// read from it without ever being in memory or on disk as a whole. The source stream stays owned by the caller.
internal sealed class CliSealedArchiveStream : Stream
{
    public static readonly byte[] Magic = "LARISESS2"u8.ToArray();
    private const int HeaderSize = 9 + CliSealedFormat.PrefixSize;
    private const int SealedChunkSize = CliSealedFormat.TagSize + CliSealedFormat.ChunkSize;

    private readonly Stream _source;
    private readonly AesGcm _gcm;
    private readonly Guid _id;
    private readonly byte[] _prefix;
    private readonly byte[] _plain = new byte[CliSealedFormat.ChunkSize];
    private readonly byte[] _sealed = new byte[SealedChunkSize];
    private readonly long _chunks;
    private readonly long _length;
    private long _loaded = -1;
    private long _position;

    private CliSealedArchiveStream(Stream source, byte[] key, Guid id, byte[] prefix, long chunks, long length)
    {
        _source = source;
        _gcm = new AesGcm(key, CliSealedFormat.TagSize);
        _id = id;
        _prefix = prefix;
        _chunks = chunks;
        _length = length;
    }

    // The source is positioned right after the magic. Null when the size cannot be that of a sealed file.
    public static CliSealedArchiveStream? Open(Stream source, byte[] key, Guid id)
    {
        var payload = source.Length - HeaderSize;
        if (payload < CliSealedFormat.TagSize) return null;
        var chunks = (payload + SealedChunkSize - 1) / SealedChunkSize;
        var length = payload - chunks * CliSealedFormat.TagSize;
        if (length < (chunks - 1) * CliSealedFormat.ChunkSize) return null;
        var prefix = new byte[CliSealedFormat.PrefixSize];
        source.ReadExactly(prefix);
        return new CliSealedArchiveStream(source, key, id, prefix, chunks, length);
    }

    // Decrypts every chunk; throws CryptographicException when one was changed, moved or removed.
    public void Authenticate()
    {
        for (var index = 0L; index < _chunks; index++) Load(index);
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty || _position >= _length) return 0;
        var index = _position / CliSealedFormat.ChunkSize;
        Load(index);
        var start = (int)(_position - index * CliSealedFormat.ChunkSize);
        var available = (int)Math.Min(CliSealedFormat.ChunkSize - start, _length - _position);
        var count = Math.Min(available, buffer.Length);
        _plain.AsSpan(start, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    private void Load(long index)
    {
        if (index == _loaded) return;
        var last = index == _chunks - 1;
        var size = last ? (int)(_length - index * CliSealedFormat.ChunkSize) : CliSealedFormat.ChunkSize;
        _source.Position = HeaderSize + index * SealedChunkSize;
        _source.ReadExactly(_sealed.AsSpan(0, CliSealedFormat.TagSize + size));
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> associated = stackalloc byte[21];
        CliSealedFormat.Describe(nonce, associated, _prefix, _id, index, last);
        _loaded = -1;
        _gcm.Decrypt(nonce, _sealed.AsSpan(CliSealedFormat.TagSize, size), _sealed.AsSpan(0, CliSealedFormat.TagSize), _plain.AsSpan(0, size), associated);
        _loaded = index;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _length + offset
        };
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gcm.Dispose();
        base.Dispose(disposing);
    }
}
