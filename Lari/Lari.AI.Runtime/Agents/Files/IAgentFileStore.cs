namespace Lari.AI.Runtime.Agents.Files;

/// <summary>Durable-enough local staging for files used by agent runs.</summary>
public interface IAgentFileStore
{
    /// <summary>Saves the content as a file of the user in the tenant and returns its reference.</summary>
    Task<AgentFileReference> SaveAsync(
        Stream content,
        string fileName,
        string? contentType,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a pre-session upload into the private workspace for a concrete
    /// chat session. Calling this for an already attached file is idempotent.
    /// </summary>
    Task<AgentFileReference?> AttachToSessionAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Undoes <see cref="AttachToSessionAsync"/>: moves a file of the session back to the pre-session uploads, so the user can
    /// send it in another conversation. Used when the request that attached it is refused. Returns <c>null</c> when the session
    /// holds no such file, or when the store cannot detach (the default for a store that does not implement it).
    /// </summary>
    Task<AgentFileReference?> DetachFromSessionAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<AgentFileReference?>(null);

    /// <summary>
    /// The files attached to a session of the user, oldest first. A store that cannot list them answers with none (the default).
    /// </summary>
    Task<IReadOnlyList<AgentFileReference>> ListSessionAsync(
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<AgentFileReference>>([]);

    /// <summary>Returns the reference of the file, or <c>null</c> when the user has no such file.</summary>
    Task<AgentFileReference?> GetAsync(
        string fileId,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default,
        string? sessionId = null);

    /// <summary>
    /// Records the number of lines of the file and returns the updated reference; <c>null</c> when there is no such file.
    /// </summary>
    Task<AgentFileReference?> UpdateLineCountAsync(
        string fileId,
        string tenantId,
        string userId,
        long lineCount,
        CancellationToken cancellationToken = default,
        string? sessionId = null);

    /// <summary>
    /// Persists the parser's normalized text beside the original upload and
    /// returns a reference whose <see cref="AgentFileReference.ReadablePath"/>
    /// can be passed to the file tools.
    /// </summary>
    Task<AgentFileReference?> SaveReadableContentAsync(
        string fileId,
        string tenantId,
        string userId,
        string content,
        CancellationToken cancellationToken = default,
        string? sessionId = null);

    /// <summary>Opens the content of the file for reading; <c>null</c> when the user has no such file.</summary>
    Task<Stream?> OpenReadAsync(
        string fileId,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default,
        string? sessionId = null);

    /// <summary>
    /// The text of the file, at most <paramref name="maxCharacters"/>: the parser's normalized text when there is one, else the
    /// file itself when it is a text type. <c>null</c> when the user has no such file or it holds no readable text.
    /// </summary>
    async Task<string?> ReadTextAsync(
        string fileId,
        string tenantId,
        string userId,
        int maxCharacters,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        var reference = await GetAsync(fileId, tenantId, userId, cancellationToken, sessionId).ConfigureAwait(false);
        if (reference is null || !AgentFileText.IsTextual(reference.ContentType, reference.FileName))
        {
            return null;
        }

        await using var stream = await OpenReadAsync(fileId, tenantId, userId, cancellationToken, sessionId).ConfigureAwait(false);
        return stream is null ? null : await AgentFileText.ReadAsync(stream, maxCharacters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the file; <c>false</c> when there was none.</summary>
    Task<bool> DeleteAsync(
        string fileId,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default,
        string? sessionId = null);

    /// <summary>Deletes the expired files and returns how many.</summary>
    Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default);
}
