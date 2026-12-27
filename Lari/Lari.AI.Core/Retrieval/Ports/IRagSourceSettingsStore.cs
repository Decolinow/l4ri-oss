namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Who may download source files: the tenant switch and the documents that are reference only. It is kept apart from the
/// document records so that a change takes effect at once and is never overwritten by a running ingestion.
/// </summary>
public interface IRagSourceSettingsStore
{
    /// <summary>Whether the tenant allows downloading source documents; <c>false</c> when nothing was saved.</summary>
    ValueTask<bool> GetAllowDownloadAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Saves the tenant switch.</summary>
    ValueTask SetAllowDownloadAsync(string tenantId, bool allowDownload, CancellationToken cancellationToken = default);

    /// <summary>Returns which of the documents are reference only; the others follow the tenant setting.</summary>
    ValueTask<IReadOnlySet<Guid>> GetReferenceOnlyAsync(
        string tenantId,
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default);

    /// <summary>Marks a document as reference only, or puts it back to following the tenant setting.</summary>
    ValueTask SetReferenceOnlyAsync(
        string tenantId,
        Guid documentId,
        bool referenceOnly,
        CancellationToken cancellationToken = default);
}
