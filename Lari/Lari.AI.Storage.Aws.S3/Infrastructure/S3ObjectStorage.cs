using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Storage.Aws.S3.Infrastructure;

/// <summary>
/// Amazon S3 <see cref="IObjectStorage"/> implementation (descriptor
/// <c>aws-s3</c>). Objects are stored under opaque, namespace-safe keys in a
/// single bucket; <see cref="StoredObject.ContentType"/> and
/// <c>FileName</c> round-trip via S3 user metadata
/// (<c>x-amz-meta-lari-file-name</c>). Missing keys surface as <c>null</c>
/// (get/open) or <c>false</c> (delete/exists) via the S3 <c>NotFound</c>
/// status. Listing is paginated and best-effort (the cloud
/// behavior). Large objects stream directly; at or above 64 MiB the
/// transfer utility switches to multipart automatically.
/// </summary>
public sealed class S3ObjectStorage : IObjectStorage, IObjectStorageStatistics, IDisposable
{
    /// <summary>Name of the provider: <c>aws-s3</c>.</summary>
    public const string ProviderNameValue = "aws-s3";

    /// <summary>User-metadata key carrying the original file name.</summary>
    private const string FileNameMetadataKey = "lari-file-name";

    /// <summary>
    /// Objects at or above this size use the multipart transfer path instead
    /// of a single PutObject (bounded memory + resumable parts).
    /// </summary>
    private const long MultipartUploadThresholdBytes = 64L * 1024 * 1024;

    private readonly IAmazonS3 _client;
    private readonly TransferUtility _transferUtility;
    private readonly string _bucket;
    private long _maxBufferedReadBytes = new AwsS3StorageOptions().MaxBufferedReadBytes;
    private int _maxListedKeys = new AwsS3StorageOptions().MaxListedKeys;

    /// <summary>Creates the provider from the options.</summary>
    public S3ObjectStorage(IOptions<AwsS3StorageOptions> options)
        : this(options.Value)
    {
    }

    /// <summary>
    /// Creates the provider from the options. Throws <see cref="ArgumentException"/> when <c>Bucket</c> is blank.
    /// </summary>
    public S3ObjectStorage(AwsS3StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _bucket = string.IsNullOrWhiteSpace(options.Bucket)
            ? throw new ArgumentException("AwsS3StorageOptions.Bucket is required.", nameof(options))
            : options.Bucket;

        _maxBufferedReadBytes = options.MaxBufferedReadBytes;
        _maxListedKeys = options.MaxListedKeys;
        _client = CreateClient(options);
        _transferUtility = new TransferUtility(_client);
    }

    /// <summary>Uses an already-configured SDK client (tests substitute a recording client).</summary>
    internal S3ObjectStorage(IAmazonS3 client, AwsS3StorageOptions options)
        : this(client, options.Bucket)
    {
        _maxBufferedReadBytes = options.MaxBufferedReadBytes;
        _maxListedKeys = options.MaxListedKeys;
    }

    internal S3ObjectStorage(IAmazonS3 client, string bucket)
    {
        _client = client;
        _bucket = bucket;
        _transferUtility = new TransferUtility(_client);
    }

    /// <inheritdoc />
    public string ProviderName => ProviderNameValue;

    /// <summary>
    /// Builds the S3 client from <paramref name="options"/>: explicit
    /// credentials when both are configured, otherwise the AWS default
    /// credential chain; a custom <c>ServiceURL</c> (with optional path-style
    /// addressing) when an emulator/alternative endpoint is configured.
    /// </summary>
    public static IAmazonS3 CreateClient(AwsS3StorageOptions options)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.ForcePathStyle,
        };

        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl;
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.USEast1;
        }

        var accessKey = options.AccessKeyId?.Trim();
        var secretKey = options.SecretAccessKey?.Trim();
        var hasAccessKey = !string.IsNullOrWhiteSpace(accessKey);
        var hasSecretKey = !string.IsNullOrWhiteSpace(secretKey);
        if (hasAccessKey != hasSecretKey)
        {
            throw new ArgumentException(
                "AwsS3StorageOptions requires both AccessKeyId and SecretAccessKey (or neither, to use the AWS default credential chain).",
                nameof(options));
        }

        return hasAccessKey
            ? new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), config)
            : new AmazonS3Client(config);
    }

    /// <inheritdoc />
    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        var key = StorageKeyValidator.Validate(obj.Key);
        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = key,
            ContentType = obj.ContentType,
            InputStream = new MemoryStream(obj.Content),
        };
        AddFileNameMetadata(request, obj.FileName);

        await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
        return key;
    }

    /// <inheritdoc />
    public async Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            using var response = await _client
                .GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = normalized }, cancellationToken)
                .ConfigureAwait(false);
            // Refused from the declared length, before anything is allocated for it.
            ObjectStorageLimits.EnsureReadable(normalized, response.ContentLength, _maxBufferedReadBytes);
            var body = await ReadBodyAsync(response, normalized, _maxBufferedReadBytes, cancellationToken).ConfigureAwait(false);

            var fileName = ReadUserMetadata(response.Metadata, FileNameMetadataKey);
            var contentType = string.IsNullOrWhiteSpace(response.Headers.ContentType)
                ? "application/octet-stream"
                : response.Headers.ContentType;

            return new StoredObject(
                normalized,
                body,
                contentType,
                response.ContentLength,
                fileName);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        if (!await ExistsAsync(normalized, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await _client
            .DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = normalized }, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>One metadata (HEAD) request: type, size and file name without the content.</summary>
    public async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            var response = await _client
                .GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = normalized }, cancellationToken)
                .ConfigureAwait(false);
            var contentType = string.IsNullOrWhiteSpace(response.Headers.ContentType)
                ? "application/octet-stream"
                : response.Headers.ContentType;
            return new StoredObjectInfo(
                normalized, contentType, response.ContentLength, ReadUserMetadata(response.Metadata, FileNameMetadataKey));
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            await _client
                .GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = normalized }, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = ObjectStorageLimits.ValidatePrefix(prefix) };
        var keys = new List<string>();
        do
        {
            var response = await _client.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            foreach (var obj in response.S3Objects ?? [])
            {
                keys.Add(obj.Key);
                ObjectStorageLimits.EnsureListable(keys.Count, _maxListedKeys);
            }

            if (response.IsTruncated != true)
            {
                break;
            }

            request.ContinuationToken = response.NextContinuationToken;
        }
        while (true);

        return keys;
    }

    /// <summary>The objects and bytes under a prefix from the <c>ListObjectsV2</c> pages (each object carries its size); stops at the cap.</summary>
    public async Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
    {
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = ObjectStorageLimits.ValidatePrefix(prefix) };
        long files = 0, bytes = 0;
        do
        {
            var response = await _client.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            foreach (var obj in response.S3Objects ?? [])
            {
                if (files >= maxObjects)
                {
                    return new ObjectStorageStatistics(files, bytes, Truncated: true);
                }

                files++;
                bytes += obj.Size ?? 0;
            }

            if (response.IsTruncated != true)
            {
                break;
            }

            request.ContinuationToken = response.NextContinuationToken;
        }
        while (true);

        return new ObjectStorageStatistics(files, bytes, Truncated: false);
    }

    /// <summary>
    /// Reads one page of two keys (so that a layout marker that sorts first is followed by one more) instead of
    /// the whole listing.
    /// </summary>
    public async Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default)
    {
        var response = await _client.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = _bucket, MaxKeys = 2 },
            cancellationToken).ConfigureAwait(false);
        return (response.S3Objects ?? [])
            .Select(obj => obj.Key)
            .FirstOrDefault(key => !string.Equals(key, excludeKey, StringComparison.Ordinal));
    }

    /// <summary>
    /// Streamed write: non-seekable input is buffered and routed through
    /// the byte[] path (the SDK needs a seekable stream to compute the signed
    /// content length); seekable input streams directly via PutObject, and at
    /// or above <see cref="MultipartUploadThresholdBytes"/> via the multipart
    /// transfer utility. The caller owns the stream.
    /// </summary>
    public async Task<string> PutAsync(
        Stream content,
        string key,
        string contentType,
        long sizeBytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = StorageKeyValidator.Validate(key);

        if (!content.CanSeek)
        {
            // The SDK needs a seekable body to compute the payload signature and
            // Content-Length. Spool non-seekable input to a delete-on-close temp
            // file so the object never has to fit in memory, then upload the
            // spool through the seekable path.
            await using var spool = new FileStream(
                Path.Combine(Path.GetTempPath(), $"lari-s3-put-{Guid.NewGuid():N}.bin"),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await content.CopyToAsync(spool, cancellationToken).ConfigureAwait(false);
            spool.Position = 0;
            return await PutAsync(spool, normalized, contentType, sizeBytes, fileName, cancellationToken)
                .ConfigureAwait(false);
        }

        if (sizeBytes >= MultipartUploadThresholdBytes)
        {
            var multipart = new TransferUtilityUploadRequest
            {
                BucketName = _bucket,
                Key = normalized,
                ContentType = contentType,
                InputStream = content,
            };
            AddFileNameMetadata(multipart, fileName);

            await _transferUtility.UploadAsync(multipart, cancellationToken).ConfigureAwait(false);
            return normalized;
        }

        var put = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = normalized,
            ContentType = contentType,
            InputStream = content,
        };
        AddFileNameMetadata(put, fileName);

        await _client.PutObjectAsync(put, cancellationToken).ConfigureAwait(false);
        return normalized;
    }

    /// <summary>
    /// Streamed read: returns the live SDK response stream (wrapped so
    /// the underlying response is disposed with the stream), or <c>null</c>
    /// for a missing key.
    /// </summary>
    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            var response = await _client
                .GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = normalized }, cancellationToken)
                .ConfigureAwait(false);
            return new ResponseStream(response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(string key, long offset, long? length, CancellationToken cancellationToken)
    {
        ObjectStorageRanges.Validate(offset, length);
        var normalized = StorageKeyValidator.Validate(key);
        var request = new GetObjectRequest { BucketName = _bucket, Key = normalized };
        if (offset > 0 || length is not null)
        {
            // An open-ended range is "bytes=offset-"; AWS accepts the end of the range as the last byte, inclusive.
            request.ByteRange = length is { } count ? new ByteRange(offset, offset + count - 1) : new ByteRange($"bytes={offset}-");
        }

        try
        {
            var response = await _client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
            return new ResponseStream(response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Presigned GET URL — a local SigV4 signing computation using
    /// the client's configured credentials; no network round trip.
    /// </summary>
    public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        var url = _client.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = normalized,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(expiresIn),
            // The SDK signs https unless told otherwise, whatever the scheme of the configured endpoint is: an S3-compatible service
            // reached over plain http (a local emulator, an in-cluster MinIO) would get a URL it does not serve.
            Protocol = IsPlainHttpEndpoint(_client.Config.ServiceURL) ? Protocol.HTTP : Protocol.HTTPS,
        });
        return Task.FromResult<string?>(url);
    }

    private static bool IsPlainHttpEndpoint(string? serviceUrl)
        => serviceUrl is not null && serviceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public void Dispose()
    {
        _transferUtility.Dispose();
        _client.Dispose();
    }

    private static void AddFileNameMetadata(PutObjectRequest request, string? fileName)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            request.Metadata.Add(FileNameMetadataKey, fileName);
        }
    }

    private static void AddFileNameMetadata(TransferUtilityUploadRequest request, string? fileName)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            request.Metadata.Add(FileNameMetadataKey, fileName);
        }
    }

    /// <summary>
    /// Materializes the response body for the byte[]-based <see cref="GetAsync"/>
    /// contract. When the SDK reports the length, the array is allocated once
    /// at that size (no MemoryStream growth or <c>ToArray</c> copy). Streaming
    /// callers should use <see cref="OpenReadAsync(string, CancellationToken)"/> instead.
    /// </summary>
    private static async Task<byte[]> ReadBodyAsync(GetObjectResponse response, string key, long maxBytes, CancellationToken cancellationToken)
    {
        if (response.ContentLength is >= 0 and <= int.MaxValue)
        {
            var body = new byte[(int)response.ContentLength];
            await response.ResponseStream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
            return body;
        }

        return await ObjectStorageLimits.ReadToEndAsync(response.ResponseStream, key, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    private static string? ReadUserMetadata(Amazon.S3.Model.MetadataCollection metadata, string key)
    {
        foreach (var metadataKey in metadata.Keys)
        {
            var normalizedKey = metadataKey.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase)
                ? metadataKey["x-amz-meta-".Length..]
                : metadataKey;
            if (string.Equals(normalizedKey, key, StringComparison.OrdinalIgnoreCase))
            {
                var value = metadata[metadataKey];
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    /// <summary>
    /// Disposes the S3 <see cref="GetObjectResponse"/> together with its
    /// stream, so a caller that only disposes the returned stream still
    /// closes the underlying HTTP response.
    /// </summary>
    private sealed class ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;
        private bool _disposed;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
            => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer)
            => _inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin)
            => _inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (disposing)
            {
                _inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
