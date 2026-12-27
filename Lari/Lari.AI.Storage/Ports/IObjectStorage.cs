using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;

namespace Lari.AI.Storage.Ports;

/// <summary>
/// Provider-agnostic object (blob) storage contract. Implementations are registered
/// into <see cref="IStorageProviderRegistry"/> under their stable lower-case
/// provider name and self-register a <c>ModuleCategory.Storage</c> descriptor.
/// Consumers never bind to a concrete provider; they resolve one per usage via
/// <c>IStorageUsageResolver</c>.
/// </summary>
public interface IObjectStorage
{
    /// <summary>
    /// Stable lower-case provider name (e.g. <c>storage-local</c>), matching
    /// the registered <c>ModuleDescriptor.Name</c>.
    /// </summary>
    string ProviderName { get; }

    /// <summary>
    /// Stores <paramref name="obj"/> and returns the stored key (which may
    /// normalize the input key).
    /// </summary>
    Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default);

    /// <summary>Returns the stored object, or <c>null</c> for a missing key.</summary>
    Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Deletes the object. Returns <c>true</c> when it existed and was removed.</summary>
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Returns whether an object exists for <paramref name="key"/>.</summary>
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists object keys, optionally filtered by a key <paramref name="prefix"/>.
    /// Cloud providers page through the whole listing and propagate a page failure as an exception
    /// instead of returning a partial result; the on-disk provider lists fully.
    /// </summary>
    Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores <paramref name="content"/> under <paramref name="key"/>. The
    /// default implementation buffers the stream into memory and routes through
    /// <see cref="PutAsync(StoredObject, CancellationToken)"/>; providers that
    /// need bounded-memory transfers for large objects override this to stream
    /// directly. The stream must not be disposed by the caller before
    /// the returned task completes.
    /// </summary>
    async Task<string> PutAsync(
        Stream content,
        string key,
        string contentType,
        long sizeBytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return await PutAsync(
            new StoredObject(key, buffer.ToArray(), contentType, sizeBytes, fileName),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the stored object's content for reading, or returns <c>null</c> for
    /// a missing key. The default implementation materializes the whole object
    /// via <see cref="GetAsync"/>; providers that support streaming reads
    /// override this to return a live stream. The returned stream must
    /// be disposed by the caller.
    /// </summary>
    async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var obj = await GetAsync(key, cancellationToken).ConfigureAwait(false);
        return obj is null ? null : new MemoryStream(obj.Content);
    }

    /// <summary>
    /// Opens a byte range of the stored object, starting at <paramref name="offset"/> and ending after <paramref name="length"/> bytes
    /// (or at the end of the object when <paramref name="length"/> is <c>null</c>), or returns <c>null</c> for a missing key. The
    /// default implementation opens the whole object and discards the start; the built-in providers override it with a native range
    /// read so an offset costs no transfer. The returned stream must be disposed by the caller.
    /// </summary>
    async Task<Stream?> OpenReadAsync(string key, long offset, long? length, CancellationToken cancellationToken)
    {
        ObjectStorageRanges.Validate(offset, length);
        var stream = await OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        return stream is null ? null : await ObjectStorageRanges.SliceAsync(stream, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the content type, size and file name of the stored object without its content, or <c>null</c> for a
    /// missing key. The default implementation loads the whole object through <see cref="GetAsync"/>; providers
    /// that can answer from metadata override it so a caller that only needs the type and size (for example a
    /// publishing adapter that streams the content afterwards) does not pay for a full read.
    /// </summary>
    async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        var obj = await GetAsync(key, cancellationToken).ConfigureAwait(false);
        return obj is null ? null : new StoredObjectInfo(obj.Key, obj.ContentType, obj.SizeBytes, obj.FileName);
    }

    /// <summary>
    /// Returns any key of the whole store other than <paramref name="excludeKey"/>, or <c>null</c> when there is
    /// none. The storage layout guard uses it to learn whether a store already holds data. The default
    /// implementation takes the first such key of <see cref="ListAsync"/>, which is expensive for a store with a
    /// large listing; the built-in providers override it and read one small page.
    /// </summary>
    async Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default)
    {
        var keys = await ListAsync(null, cancellationToken).ConfigureAwait(false);
        return keys.FirstOrDefault(key => !string.Equals(key, excludeKey, StringComparison.Ordinal));
    }

    /// <summary>
    /// Returns a time-limited, publicly-fetchable URL for the stored object,
    /// or <c>null</c> when this provider/configuration cannot produce one
    /// — e.g. <c>storage-local</c> has no public serving endpoint
    /// by design, and GCS requires a JSON service-account credential capable
    /// of signing rather than Application Default Credentials. Callers must
    /// treat <c>null</c> as "unsupported here," not as an error to retry.
    /// The default implementation returns <c>null</c>; providers that can
    /// actually sign a URL (S3, Azure Blob, GCS with a signing credential)
    /// override this.
    /// </summary>
    Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);
}
