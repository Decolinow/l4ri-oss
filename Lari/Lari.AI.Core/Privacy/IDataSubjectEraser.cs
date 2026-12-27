namespace Lari.AI.Core.Privacy;

/// <summary>What to erase for one data subject, who is a user of one tenant.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="UserId">The user id of the data subject, as the memories and conversations are stored under it.</param>
public sealed record DataSubjectErasureRequest(string TenantId, string UserId)
{
    /// <summary>Knowledge base documents that hold the subject's personal data, whoever uploaded them. Empty by default.</summary>
    public IReadOnlyList<Guid> DocumentIds { get; init; } = [];

    /// <summary>
    /// Also erases every knowledge base document whose last upload or update was made by the subject. Off by default, because a
    /// document a person uploaded often belongs to the organization and says nothing about that person.
    /// </summary>
    public bool IncludeUploadedDocuments { get; init; }
}

/// <summary>What an erasure removed, what it could not remove and what it does not cover.</summary>
/// <param name="MemoriesDeleted">Memories removed from every memory tier.</param>
/// <param name="ConversationsDeleted">Conversations removed with their messages, runs and saved long messages.</param>
/// <param name="DocumentsDeleted">Knowledge base documents removed with their chunks and source files.</param>
/// <param name="KeptUploadedDocumentIds">Documents the subject uploaded that were not erased; the caller decides whether to name them.</param>
/// <param name="Failures">Stores that could not be cleaned, one line each. Repeating the same request retries them.</param>
/// <param name="NotReached">Data this erasure does not cover in this host.</param>
public sealed record DataSubjectErasureResult(
    int MemoriesDeleted,
    int ConversationsDeleted,
    int DocumentsDeleted,
    IReadOnlyList<Guid> KeptUploadedDocumentIds,
    IReadOnlyList<string> Failures,
    IReadOnlyList<string> NotReached)
{
    /// <summary>Uploaded and generated media files of the subject that were removed.</summary>
    public int MediaDeleted { get; init; }

    /// <summary>Whether every store that is covered confirmed the erasure.</summary>
    public bool Complete => Failures.Count == 0;
}

/// <summary>
/// The uploaded and generated media of one user, as the eraser reaches it. The storage package implements it over the user media store.
/// </summary>
public interface IDataSubjectMediaStore
{
    /// <summary>Deletes every media file of the user, records included, and returns how many files were removed. Throws when one stays.</summary>
    Task<int> DeleteAllForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Erases the memories, conversations, media and knowledge base documents of one data subject. The port does not authorize the caller
/// and writes no audit entry: the host does both before and after the call.
/// </summary>
public interface IDataSubjectEraser
{
    /// <summary>
    /// Erases the data of the subject. A store that fails does not stop the others; it is named in
    /// <see cref="DataSubjectErasureResult.Failures"/>. Cannot be undone.
    /// </summary>
    Task<DataSubjectErasureResult> EraseAsync(DataSubjectErasureRequest request, CancellationToken cancellationToken = default);
}
