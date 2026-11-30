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
