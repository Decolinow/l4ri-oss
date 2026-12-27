using System.Net;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Storage.Google.Gcs.Infrastructure;

/// <summary>
/// Google Cloud Storage <see cref="IObjectStorage"/> implementation (
/// descriptor <c>gcp-gcs</c>). Objects are stored under opaque,
/// namespace-safe keys in a single bucket; <see cref="StoredObject.ContentType"/>
/// and <c>FileName</c> round-trip via GCS object metadata
/// (<c>x-goog-meta-lari-file-name</c>). Missing keys surface as <c>null</c>
/// (get/open) or <c>false</c> (delete/exists) via the 404 status. Listing is
/// paginated and best-effort. Large objects stream directly; reads are
/// materialized to a temp file because the GCS SDK exposes no lazy download
/// stream.
/// </summary>
public sealed class GcsObjectStorage : IObjectStorage, IObjectStorageStatistics, IDisposable
{
    /// <summary>Name of the provider: <c>gcp-gcs</c>.</summary>
    public const string ProviderNameValue = "gcp-gcs";

    /// <summary>Object-metadata key carrying the original file name.</summary>
    private const string FileNameMetadataKey = "lari-file-name";

    private Lazy<StorageClient> _client;
    private readonly string _bucket;
    private readonly long _maxBufferedReadBytes;
    private readonly int _maxListedKeys;
    private readonly string? _jsonCredentialsPath;
    private readonly Lazy<UrlSigner>? _urlSigner;

    /// <summary>Creates the provider from the options.</summary>
    public GcsObjectStorage(IOptions<GcsStorageOptions> options)
        : this(options.Value)
    {
    }

    /// <summary>Creates the provider from the options.</summary>
    public GcsObjectStorage(GcsStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _bucket = string.IsNullOrWhiteSpace(options.Bucket)
            ? throw new ArgumentException("GcsStorageOptions.Bucket is required.", nameof(options))
            : options.Bucket;

        _maxBufferedReadBytes = options.MaxBufferedReadBytes;
        _maxListedKeys = options.MaxListedKeys;
        _client = new Lazy<StorageClient>(() => CreateClient(options), LazyThreadSafetyMode.ExecutionAndPublication);
        _jsonCredentialsPath = options.JsonCredentialsPath;
        _urlSigner = string.IsNullOrWhiteSpace(_jsonCredentialsPath)
            ? null
            : new Lazy<UrlSigner>(() => UrlSigner.FromCredential(LoadSigningCredential(_jsonCredentialsPath)), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal GcsObjectStorage(GcsStorageOptions options, StorageClient client)
        : this(options)
    {
        _client = new Lazy<StorageClient>(() => client);
    }

    /// <inheritdoc />
    public string ProviderName => ProviderNameValue;

    /// <summary>
    /// Builds the GCS client: the <c>STORAGE_EMULATOR_HOST</c> environment
    /// variable (emulator, unauthenticated) wins; then
    /// <see cref="GcsStorageOptions.JsonCredentialsPath"/>; otherwise
    /// Application Default Credentials.
    /// </summary>
    public static StorageClient CreateClient(GcsStorageOptions options)
    {
        var emulatorHost = Environment.GetEnvironmentVariable("STORAGE_EMULATOR_HOST");
        if (!string.IsNullOrWhiteSpace(emulatorHost))
        {
            // Google.Cloud.Storage.V1's built-in STORAGE_EMULATOR_HOST mode is
            // intended for the Firebase Storage emulator, whose routes omit
            // the GCS JSON API prefix. fake-gcs-server implements the JSON API
            // and needs requests under /storage/v1/.
            var emulatorBaseUri = emulatorHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || emulatorHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? emulatorHost
                    : $"http://{emulatorHost}";

            return new StorageClientBuilder
            {
                BaseUri = $"{emulatorBaseUri.TrimEnd('/')}/storage/v1/",
                UnauthenticatedAccess = true,
            }.Build();
        }

        if (!string.IsNullOrWhiteSpace(options.JsonCredentialsPath))
        {
#pragma warning disable CS0618 // GoogleCredential.FromFile is obsolete but still supported; CredentialFactory replacement is not yet available in the referenced package version.
            return StorageClient.Create(GoogleCredential.FromFile(options.JsonCredentialsPath));
#pragma warning restore CS0618
        }

        return StorageClient.Create();
    }

    /// <inheritdoc />
    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        var key = StorageKeyValidator.Validate(obj.Key);
        var gcsObject = new global::Google.Apis.Storage.v1.Data.Object
        {
            Bucket = _bucket,
            Name = key,
            ContentType = obj.ContentType,
        };
        AddFileNameMetadata(gcsObject, obj.FileName);

        await _client.Value.UploadObjectAsync(gcsObject, new MemoryStream(obj.Content), null, cancellationToken).ConfigureAwait(false);
        return key;
    }

    /// <inheritdoc />
    public async Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            var metadata = await _client.Value.GetObjectAsync(_bucket, normalized, null, cancellationToken).ConfigureAwait(false);
            ObjectStorageLimits.EnsureReadable(normalized, checked((long)(metadata.Size ?? 0UL)), _maxBufferedReadBytes);
            // The object may have been replaced since its metadata was read, so the destination is bounded too.
            await using var buffer = ObjectStorageLimits.CreateBuffer(normalized, _maxBufferedReadBytes);
            await _client.Value.DownloadObjectAsync(_bucket, normalized, buffer, null, cancellationToken).ConfigureAwait(false);

            var fileName = ReadUserMetadata(metadata.Metadata, FileNameMetadataKey);
            var contentType = string.IsNullOrWhiteSpace(metadata.ContentType)
                ? "application/octet-stream"
                : metadata.ContentType;
            var sizeBytes = metadata.Size.HasValue
                ? checked((long)metadata.Size.Value)
                : buffer.Length;

            return new StoredObject(normalized, buffer.ToArray(), contentType, sizeBytes, fileName);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>One metadata request: type, size and file name without the content.</summary>
    public async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            var metadata = await _client.Value.GetObjectAsync(_bucket, normalized, null, cancellationToken).ConfigureAwait(false);
            var contentType = string.IsNullOrWhiteSpace(metadata.ContentType)
                ? "application/octet-stream"
                : metadata.ContentType;
            return new StoredObjectInfo(
                normalized, contentType, checked((long)(metadata.Size ?? 0UL)), ReadUserMetadata(metadata.Metadata, FileNameMetadataKey));
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            await _client.Value.DeleteObjectAsync(_bucket, normalized, null, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            await _client.Value.GetObjectAsync(_bucket, normalized, null, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var safePrefix = ObjectStorageLimits.ValidatePrefix(prefix);
        var keys = new List<string>();
        await foreach (var obj in _client.Value.ListObjectsAsync(_bucket, safePrefix).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(obj.Name);
            ObjectStorageLimits.EnsureListable(keys.Count, _maxListedKeys);
        }

        return keys;
    }

    /// <summary>The objects and bytes under a prefix from the listing (each object carries its size); stops at the cap.</summary>
    public async Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
    {
        long files = 0, bytes = 0;
        await foreach (var obj in _client.Value.ListObjectsAsync(_bucket, ObjectStorageLimits.ValidatePrefix(prefix)).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (files >= maxObjects)
            {
                return new ObjectStorageStatistics(files, bytes, Truncated: true);
            }

            files++;
            bytes += (long)(obj.Size ?? 0UL);
        }

        return new ObjectStorageStatistics(files, bytes, Truncated: false);
    }

    /// <summary>
    /// Reads pages of two names (so that a layout marker that sorts first is followed by one more) until one holds another key or
    /// the listing ends, instead of the whole listing. The service may answer an empty page that still continues.
    /// </summary>
    public async Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default)
    {
        var options = new ListObjectsOptions { PageSize = 2 };
        await foreach (var page in _client.Value.ListObjectsAsync(_bucket, null, options).AsRawResponses()
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var found = (page.Items ?? [])
                .Select(obj => obj.Name)
                .FirstOrDefault(name => !string.Equals(name, excludeKey, StringComparison.Ordinal));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Streamed write: <c>UploadObjectAsync</c> streams the caller's
    /// content without materializing it. The caller owns the stream.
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

        var gcsObject = new global::Google.Apis.Storage.v1.Data.Object
        {
            Bucket = _bucket,
            Name = normalized,
            ContentType = contentType,
        };
        AddFileNameMetadata(gcsObject, fileName);

        await _client.Value.UploadObjectAsync(gcsObject, content, null, cancellationToken).ConfigureAwait(false);
        return normalized;
    }

    /// <summary>
    /// Streamed read: downloads the object to a unique temp file and
    /// returns a stream that deletes the file on dispose (the GCS SDK has no
    /// lazy download stream), or <c>null</c> for a missing key.
    /// </summary>
    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        try
        {
            await _client.Value.GetObjectAsync(_bucket, normalized, null, cancellationToken).ConfigureAwait(false);

            var tempPath = Path.Combine(Path.GetTempPath(), $"lari-gcs-{Guid.NewGuid():N}.bin");
            try
            {
                await using (var file = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true))
                {
                    await _client.Value.DownloadObjectAsync(_bucket, normalized, file, null, cancellationToken).ConfigureAwait(false);
                }

                return new TempFileReadStream(tempPath);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(string key, long offset, long? length, CancellationToken cancellationToken)
    {
        ObjectStorageRanges.Validate(offset, length);
        var normalized = StorageKeyValidator.Validate(key);
        if (offset == 0 && length is null)
        {
            return await OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await _client.Value.GetObjectAsync(_bucket, normalized, null, cancellationToken).ConfigureAwait(false);

            var tempPath = Path.Combine(Path.GetTempPath(), $"lari-gcs-{Guid.NewGuid():N}.bin");
            try
            {
                var options = new DownloadObjectOptions
                {
                    Range = new System.Net.Http.Headers.RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null),
                };
                await using (var file = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true))
                {
                    await _client.Value.DownloadObjectAsync(_bucket, normalized, file, options, cancellationToken).ConfigureAwait(false);
                }

                return new TempFileReadStream(tempPath);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Signed read URL — only supported when
    /// <see cref="GcsStorageOptions.JsonCredentialsPath"/> is configured;
    /// signing needs an actual private key, which Application Default
    /// Credentials generally cannot provide without IAM Credentials API
    /// impersonation (out of scope here), so that case returns <c>null</c>
    /// instead of throwing.
    /// </summary>
    public async Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
    {
        if (_urlSigner is null)
        {
            return null;
        }

        var normalized = StorageKeyValidator.Validate(key);
        return await _urlSigner.Value
            .SignAsync(_bucket, normalized, expiresIn, HttpMethod.Get, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }

    /// <summary>
    /// Loads a service-account credential capable of signing —
    /// <c>UrlSigner</c> requires the underlying <c>ServiceAccountCredential</c>
    /// specifically, not the generic wrapper <see cref="GoogleCredential"/>
    /// itself, since only the former exposes a private key to sign with.
    /// </summary>
    private static ServiceAccountCredential LoadSigningCredential(string jsonCredentialsPath)
    {
#pragma warning disable CS0618 // GoogleCredential.FromFile is obsolete but still supported; CredentialFactory replacement is not yet available in the referenced package version.
        var credential = GoogleCredential.FromFile(jsonCredentialsPath);
#pragma warning restore CS0618
        return credential.UnderlyingCredential as ServiceAccountCredential
            ?? throw new InvalidOperationException(
                $"The credential at '{jsonCredentialsPath}' is not a service-account key capable of signing URLs.");
    }

    private static void AddFileNameMetadata(global::Google.Apis.Storage.v1.Data.Object gcsObject, string? fileName)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            gcsObject.Metadata = new Dictionary<string, string>
            {
                [FileNameMetadataKey] = fileName,
            };
        }
    }

    private static string? ReadUserMetadata(IDictionary<string, string>? metadata, string key)
    {
        if (metadata is null)
        {
            return null;
        }

        return metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of a temp file; the next read is unaffected.
        }
    }

    /// <summary>
    /// File stream over a temp file that deletes the file on dispose, keeping
    /// bounded-memory reads without leaving temp files behind.
    /// </summary>
    private sealed class TempFileReadStream(string path) : Stream
    {
        private readonly FileStream _inner = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        private bool _disposed;

        public override bool CanRead => true;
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
                TryDelete(path);
            }

            base.Dispose(disposing);
        }
    }
}
