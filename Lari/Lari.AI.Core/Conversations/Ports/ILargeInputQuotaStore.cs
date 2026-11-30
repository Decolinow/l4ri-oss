namespace Lari.AI.Core.Conversations.Ports;

/// <summary>
/// Counts the long chat messages a session and a user have saved, so the caps of <c>Lari:Chat</c> hold across the replicas of a host. The
/// metadata files of the messages stay the authority; this store only holds the counters the caps are checked against, and a recount from the
/// files replaces them (<see cref="SetSessionUsageAsync"/>).
/// </summary>
public interface ILargeInputQuotaStore
{
    /// <summary>
    /// Atomically counts one more file of <paramref name="bytes"/> for the session and the user, or refuses with the cap that was reached
    /// (the session's file cap, its byte cap, then the user's byte cap). Two callers, in this process or in another, can never both pass a cap.
    /// </summary>
    ValueTask<LargeInputQuotaResult> TryReserveAsync(
        string tenantId, string userId, string sessionId, long bytes, LargeInputQuotaLimits limits, CancellationToken cancellationToken = default);

    /// <summary>Gives back what a reservation counted (the save failed, or the file was removed). Counters never go below zero.</summary>
    ValueTask ReleaseAsync(
        string tenantId, string userId, string sessionId, long bytes, CancellationToken cancellationToken = default);

    /// <summary>Replaces the counters of one session with a recount from its metadata files (the authority) and moves the user's total with them.</summary>
    ValueTask SetSessionUsageAsync(
        string tenantId, string userId, string sessionId, int files, long bytes, CancellationToken cancellationToken = default);

    /// <summary>Forgets the session (its messages are gone) and takes its bytes out of the user's total.</summary>
    ValueTask DeleteSessionAsync(
        string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>The three caps a reservation is checked against (<c>Lari:Chat:MaxLargeInput*</c>).</summary>
public sealed record LargeInputQuotaLimits(int MaxFilesPerSession, long MaxBytesPerSession, long MaxBytesPerUser);

/// <summary>
/// The answer to a reservation. When it is refused, <see cref="RefusedKey"/> is the configuration key of the cap that was reached (one of
/// <see cref="LargeInputQuotaKeys"/>), <see cref="Limit"/> its value and <see cref="Current"/> what was already counted against it.
/// </summary>
public sealed record LargeInputQuotaResult(bool Accepted, string? RefusedKey, long Limit, long Current)
{
    /// <summary>A result that allows the input.</summary>
    public static LargeInputQuotaResult Allowed { get; } = new(true, null, 0, 0);

    /// <summary>
    /// A result that refuses the input because the limit named by <paramref name="key"/> was reached.
    /// </summary>
    public static LargeInputQuotaResult Refused(string key, long limit, long current) => new(false, key, limit, current);
}

/// <summary>The configuration keys a refused reservation names.</summary>
public static class LargeInputQuotaKeys
{
    /// <summary>Configuration key of the most large-input files per session.</summary>
    public const string FilesPerSession = "Lari:Chat:MaxLargeInputFilesPerSession";
    /// <summary>Configuration key of the most large-input bytes per session.</summary>
    public const string BytesPerSession = "Lari:Chat:MaxLargeInputBytesPerSession";
    /// <summary>Configuration key of the most large-input bytes per user.</summary>
    public const string BytesPerUser = "Lari:Chat:MaxLargeInputBytesPerUser";
}
