namespace Lari.AI.Runtime.Conversations.LargeInput;

/// <summary>A message saved by <see cref="ILargeInputStore"/>: what the notice and the chat history report about it.</summary>
public sealed record SavedLargeInput(
    string FileId,
    string FileName,
    string ReadPath,
    long Characters,
    long Lines,
    long Bytes,
    long ApproxTokens,
    int LinesPerRead,
    bool Wrapped,
    DateTimeOffset CreatedAt);

/// <summary>
/// The text of a saved message as it is on disk now. <see cref="ModifiedSinceSent"/> is true when the file no longer matches the
/// SHA-256 recorded when it was saved (something changed it); the text is still returned.
/// </summary>
public sealed record LargeInputContent(string Text, bool ModifiedSinceSent);

/// <summary>
/// Keeps the full text of a chat message that was too long for the model context, as one file in the session workspace that the
/// file tools read. The content is preserved; only line endings are normalized and a line longer than the configured maximum is
/// wrapped. The chat shows this same file, so the store records its SHA-256 at save time, marks it read-only and the write tools
/// refuse the folder; a change that still happens is reported by <see cref="LargeInputContent.ModifiedSinceSent"/>. Every path
/// derives from hashed tenant, user and session identifiers, so one user cannot reach another's file even with its id.
/// </summary>
public interface ILargeInputStore
{
    /// <exception cref="LargeInputQuotaExceededException">A configured per-session or per-user cap would be exceeded.</exception>
    Task<SavedLargeInput> SaveAsync(
        string text,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>The saved text of a message, or null when it is unknown, expired or belongs to another user.</summary>
    Task<LargeInputContent?> ReadAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>True while the saved file of a message still exists (it is false once the retention removed it).</summary>
    Task<bool> ExistsAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Removes one saved message (a request that was rejected after it was saved). False when it was not there.</summary>
    Task<bool> DeleteAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Records that the session is in use, which keeps its saved messages from expiring.</summary>
    Task TouchSessionAsync(
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Removes every saved message of a session (it was deleted). Returns how many messages were removed.</summary>
    Task<int> DeleteSessionAsync(
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the messages past their retention whose session has not been used for that long.</summary>
    Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default);
}

/// <summary>A save was refused because a storage cap of <c>Lari:Chat</c> would be exceeded.</summary>
public sealed class LargeInputQuotaExceededException : Exception
{
    /// <summary>Error code of the failure.</summary>
    public const string ErrorCode = "large_input_quota_exceeded";

    /// <summary>Creates the exception for the cap, with its limit and what is already used and requested.</summary>
    public LargeInputQuotaExceededException(string cap, long limit, long used, long requested)
        : base(Describe(cap, limit, used, requested))
    {
        Cap = cap;
        Limit = limit;
        Used = used;
        Requested = requested;
    }

    /// <summary>The configuration key of the cap that was reached, for example <c>Lari:Chat:MaxLargeInputBytesPerSession</c>.</summary>
    public string Cap { get; }

    /// <summary>The limit of the cap.</summary>
    public long Limit { get; }

    /// <summary>How much of the cap is already used.</summary>
    public long Used { get; }

    /// <summary>How much the refused save asked for.</summary>
    public long Requested { get; }

    private static string Describe(string cap, long limit, long used, long requested)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return $"The saved long messages would exceed the limit {cap} ({limit.ToString("N0", inv)}; in use {used.ToString("N0", inv)}, this one needs {requested.ToString("N0", inv)}). Delete older conversations or send less text.";
    }
}
