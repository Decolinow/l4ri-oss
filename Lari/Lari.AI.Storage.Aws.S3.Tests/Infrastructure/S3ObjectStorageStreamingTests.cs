using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Storage.Aws.S3.Tests.Infrastructure;

/// <summary>
/// Verifies the S3 adapter's buffering behaviour against a recording client
/// (no network): non-seekable uploads are spooled rather than copied into a
/// MemoryStream, and streamed reads do not pull the whole body up front.
/// </summary>
public sealed class S3ObjectStorageStreamingTests
{
    private const string Bucket = "test-bucket";

    [Fact]
    public async Task PutAsync_NonSeekableInput_IsSpooledAndNotCopiedIntoMemory()
    {
        var client = new RecordingS3Client();
        using var storage = new S3ObjectStorage(client, Bucket);
        var payload = RandomBytes(256 * 1024, seed: 7);
        using var source = new OneWayStream(payload);

        await storage.PutAsync(
            source,
            "docs/non-seekable.bin",
            "application/octet-stream",
            payload.Length,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(payload.Length, source.BytesRead);
        Assert.NotNull(client.PutBody);
        Assert.IsNotType<MemoryStream>(client.PutBody);
        Assert.Equal(payload, client.PutBodyBytes);
    }

    [Fact]
    public async Task OpenReadAsync_WithARange_AsksTheServerForThatByteRange()
    {
        var client = new RecordingS3Client { GetBody = new TrackingStream(RandomBytes(64, seed: 3)) };
        using var storage = new S3ObjectStorage(client, Bucket);

        await using var bounded = await storage.OpenReadAsync("docs/a.bin", 10, 20, TestContext.Current.CancellationToken);
        Assert.NotNull(bounded);
        Assert.Equal("bytes=10-29", client.LastGetRequest!.ByteRange.FormattedByteRange);

        await using var open = await storage.OpenReadAsync("docs/a.bin", 5, null, TestContext.Current.CancellationToken);
        Assert.NotNull(open);
        Assert.Equal("bytes=5-", client.LastGetRequest!.ByteRange.FormattedByteRange);

        await using var whole = await storage.OpenReadAsync("docs/a.bin", 0, null, TestContext.Current.CancellationToken);
        Assert.NotNull(whole);
        Assert.Null(client.LastGetRequest!.ByteRange);
    }

    [Fact]
    public async Task OpenReadAsync_RefusesANegativeOffsetAndAnEmptyLength()
    {
        var body = RandomBytes(4 * 1024 * 1024, seed: 11);
        var client = new RecordingS3Client { GetBody = new TrackingStream(body) };
        using var storage = new S3ObjectStorage(client, Bucket);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.OpenReadAsync("docs/a.bin", -1, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.OpenReadAsync("docs/a.bin", 0, 0, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OpenReadAsync_DoesNotReadTheWholeBodyUpFront()
    {
        var body = RandomBytes(4 * 1024 * 1024, seed: 11);
        var client = new RecordingS3Client { GetBody = new TrackingStream(body) };
        using var storage = new S3ObjectStorage(client, Bucket);

        await using var stream = await storage.OpenReadAsync("docs/large.bin", TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        Assert.Equal(0, client.GetBody.BytesRead);

        var head = new byte[16];
        var read = await stream.ReadAsync(head, TestContext.Current.CancellationToken);

        Assert.Equal(head.Length, read);
        Assert.Equal(head, body.AsSpan(0, head.Length).ToArray());
        Assert.Equal(head.Length, client.GetBody.BytesRead);
    }

    [Fact]
    public async Task GetAsync_ReturnsTheObjectWithItsContentAndMetadata()
    {
        var body = RandomBytes(64 * 1024, seed: 13);
        var client = new RecordingS3Client
        {
            GetBody = new TrackingStream(body),
            GetContentType = "text/plain",
        };
        using var storage = new S3ObjectStorage(client, Bucket);

        var stored = await storage.GetAsync("docs/object.bin", TestContext.Current.CancellationToken);

        Assert.NotNull(stored);
        Assert.Equal(body, stored.Content);
        Assert.Equal("text/plain", stored.ContentType);
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>A stream that only reads forward, like a network body.</summary>
    private sealed class OneWayStream(byte[] data) : Stream
    {
        private int _position;

        public int BytesRead => _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Counts the bytes handed out by a read-only in-memory body.</summary>
    private sealed class TrackingStream : Stream
    {
        private readonly MemoryStream _inner;

        public TrackingStream(byte[] data)
        {
            _inner = new MemoryStream(data, writable: false);
        }

        public int BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _inner.ReadAsync(buffer, cancellationToken);
            BytesRead += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Stands in for the S3 SDK: captures the uploaded body and serves a
    /// canned download. The SDK client is never reached over the network.
    /// </summary>
    private sealed class RecordingS3Client : AmazonS3Client
    {
        public RecordingS3Client()
            : base(new BasicAWSCredentials("x", "y"), new AmazonS3Config { ServiceURL = "http://127.0.0.1:9", ForcePathStyle = true })
        {
        }

        public Stream? PutBody { get; private set; }

        public byte[]? PutBodyBytes { get; private set; }

        public TrackingStream GetBody { get; set; } = new([]);

        public string GetContentType { get; set; } = "application/octet-stream";

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            PutBody = request.InputStream;
            using var copy = new MemoryStream();
            await request.InputStream.CopyToAsync(copy, cancellationToken);
            PutBodyBytes = copy.ToArray();
            return new PutObjectResponse();
        }

        public GetObjectRequest? LastGetRequest { get; private set; }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            LastGetRequest = request;
            var body = GetBody;
            return Task.FromResult(new GetObjectResponse
            {
                ResponseStream = body,
                ContentLength = body.Length,
                Headers = { ContentType = GetContentType },
            });
        }
    }
}
