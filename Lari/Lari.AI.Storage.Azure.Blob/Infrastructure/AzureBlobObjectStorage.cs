using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Storage.Azure.Blob.Infrastructure;

/// <summary>
/// Azure Blob Storage <see cref="IObjectStorage"/> implementation (
/// descriptor <c>azure-blob</c>). Objects are stored under opaque,
/// namespace-safe blob names in a single container (auto-created on first
/// use); <see cref="StoredObject.ContentType"/> and <c>FileName</c> round-trip
/// via blob headers and blob metadata (<c>lariFileName</c>). Missing keys
/// surface as <c>null</c> (get/open) or <c>false</c> (delete/exists) via the
/// 404 status. Listing is paginated and best-effort. Large objects stream
/// directly — <c>UploadAsync</c> stages block blobs as it reads.
/// </summary>
public sealed class AzureBlobObjectStorage : IObjectStorage, IObjectStorageStatistics, IDisposable
{
    /// <summary>Name of the provider: <c>azure-blob</c>.</summary>
    public const string ProviderNameValue = "azure-blob";

    /// <summary>Blob-metadata key carrying the original file name.</summary>
    private const string FileNameMetadataKey = "lariFileName";
    private const string LegacyFileNameMetadataKey = "lari-file-name";

    private readonly BlobContainerClient _container;
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private bool _containerCreated;

    /// <summary>Creates the provider from the options.</summary>
    public AzureBlobObjectStorage(IOptions<AzureBlobStorageOptions> options)
        : this(options.Value)
    {
    }

    /// <summary>Creates the provider from the options.</summary>
    public AzureBlobObjectStorage(AzureBlobStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var container = string.IsNullOrWhiteSpace(options.Container)
            ? throw new ArgumentException("AzureBlobStorageOptions.Container is required.", nameof(options))
            : options.Container;
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            throw new ArgumentException("AzureBlobStorageOptions.ConnectionString is required.", nameof(options));
        }

        // No network at construction: the container is created lazily on first
        // use so DI registration stays deterministic (mirrors LocalFileObjectStorage
        // creating its root directory, but without a startup network round trip).
        var service = new BlobServiceClient(options.ConnectionString);
        _container = service.GetBlobContainerClient(container);
    }

    /// <inheritdoc />
    public string ProviderName => ProviderNameValue;

    /// <inheritdoc />
    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        var key = StorageKeyValidator.Validate(obj.Key);
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var blob = _container.GetBlobClient(key);
        var options = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = obj.ContentType },
        };
        AddFileNameMetadata(options, obj.FileName);

        await blob.UploadAsync(new MemoryStream(obj.Content), options, cancellationToken).ConfigureAwait(false);
        return key;
    }

    /// <inheritdoc />
    public async Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var blob = _container.GetBlobClient(normalized);
        try
        {
            var result = await blob.DownloadContentAsync(cancellationToken).ConfigureAwait(false);
            var details = result.Value.Details;
            var fileName = ReadUserMetadata(details.Metadata, FileNameMetadataKey)
                ?? ReadUserMetadata(details.Metadata, LegacyFileNameMetadataKey);
            var contentType = string.IsNullOrWhiteSpace(details.ContentType)
                ? "application/octet-stream"
                : details.ContentType;

            return new StoredObject(
                normalized,
                result.Value.Content.ToArray(),
                contentType,
                details.ContentLength,
                fileName);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var blob = _container.GetBlobClient(normalized);
        var response = await blob.DeleteIfExistsAsync(
            snapshotsOption: DeleteSnapshotsOption.None,
            conditions: null,
            cancellationToken).ConfigureAwait(false);
        return response.Value;
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var blob = _container.GetBlobClient(normalized);
        var response = await blob.ExistsAsync(cancellationToken).ConfigureAwait(false);
        return response.Value;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var keys = new List<string>();
        await foreach (var item in _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, cancellationToken).ConfigureAwait(false))
        {
            keys.Add(item.Name);
        }

        return keys;
    }

    /// <summary>The blobs and bytes under a prefix from the listing (each blob carries its content length); stops at the cap.</summary>
    public async Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
    {
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        long files = 0, bytes = 0;
        await foreach (var item in _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, cancellationToken).ConfigureAwait(false))
        {
            if (files >= maxObjects)
            {
                return new ObjectStorageStatistics(files, bytes, Truncated: true);
            }

            files++;
            bytes += item.Properties.ContentLength ?? 0;
        }

        return new ObjectStorageStatistics(files, bytes, Truncated: false);
    }

    /// <summary>
    /// Reads one page of two names (so that a layout marker that sorts first is followed by one more) instead of
    /// the whole listing.
    /// </summary>
    public async Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default)
    {
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        await foreach (var page in _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, null, cancellationToken)
            .AsPages(continuationToken: null, pageSizeHint: 2).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            return page.Values
                .Select(item => item.Name)
                .FirstOrDefault(name => !string.Equals(name, excludeKey, StringComparison.Ordinal));
        }

        return null;
    }

    /// <summary>
    /// Streamed write: <c>UploadAsync</c> reads the caller's stream in
    /// blocks and stages them — bounded memory even for very large objects.
    /// The caller owns the stream.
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
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var blob = _container.GetBlobClient(normalized);
        var options = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
        };
        AddFileNameMetadata(options, fileName);

        await blob.UploadAsync(content, options, cancellationToken).ConfigureAwait(false);
        return normalized;
    }

    /// <summary>
    /// Streamed read: returns the SDK's live download stream, or
    /// <c>null</c> for a missing key.
    /// </summary>
    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);

        var blob = _container.GetBlobClient(normalized);
        try
        {
            return await blob.OpenReadAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// SAS read URL — a local computation when the client holds a
    /// shared-key credential (<c>BlobClient.CanGenerateSasUri</c>),
    /// which every connection-string configuration this codebase supports
    /// provides; <c>null</c> otherwise instead of throwing.
    /// </summary>
    public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
    {
        var normalized = StorageKeyValidator.Validate(key);
        var blob = _container.GetBlobClient(normalized);
        if (!blob.CanGenerateSasUri)
        {
            return Task.FromResult<string?>(null);
        }

        var sasUri = blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.Add(expiresIn));
        return Task.FromResult<string?>(sasUri.ToString());
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _ensureLock.Dispose();
    }

    private async Task EnsureContainerAsync(CancellationToken cancellationToken)
    {
        if (_containerCreated)
        {
            return;
        }

        await _ensureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_containerCreated)
            {
                return;
            }

            await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            _containerCreated = true;
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    private static void AddFileNameMetadata(BlobUploadOptions options, string? fileName)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            options.Metadata = new Dictionary<string, string>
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
}
