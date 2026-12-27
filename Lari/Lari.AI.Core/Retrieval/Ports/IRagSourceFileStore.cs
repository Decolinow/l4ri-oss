namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Identifies one stored copy of the original file of a document.</summary>
public sealed record RagSourceFileKey(string TenantId, Guid CollectionId, Guid DocumentId, string Revision);

/// <summary>
/// Keeps the original files of knowledge base documents. Callers enforce who may read them: the store only moves bytes and
/// never hands out a location or a URL.
/// </summary>
public interface IRagSourceFileStore
{
    /// <summary>Stores the file.</summary>
    Task SaveAsync(
        RagSourceFileKey key,
        Stream content,
        long sizeBytes,
        string contentType,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the file, or returns <c>null</c> when there is none. The caller disposes the stream.</summary>
    Task<Stream?> OpenReadAsync(RagSourceFileKey key, CancellationToken cancellationToken = default);

    /// <summary>Deletes the file; a file that does not exist is not an error.</summary>
    Task DeleteAsync(RagSourceFileKey key, CancellationToken cancellationToken = default);
}
