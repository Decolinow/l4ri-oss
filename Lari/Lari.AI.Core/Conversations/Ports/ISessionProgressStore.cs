using Lari.AI.Core.Conversations.Domain;

namespace Lari.AI.Core.Conversations.Ports;

/// <summary>
/// Optional shared copy of the newest progress report of each running job of a conversation, so a client that reconnects to another replica
/// still sees the jobs. It holds ephemeral state only: every entry carries its own end of life and nothing here is part of the conversation.
/// Without one the progress is kept in the memory of the process that received it.
/// </summary>
public interface ISessionProgressStore
{
    /// <summary>Stores the report of a job, replacing the earlier one of the same job, until <paramref name="expiresAt"/>.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="update">The report with its revision.</param>
    /// <param name="expiresAt">When the entry ends.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    ValueTask SetAsync(string tenantId, Guid sessionId, MediaJobProgressUpdate update, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>The reports of the session that have not ended, oldest revision first.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    ValueTask<IReadOnlyList<MediaJobProgressUpdate>> ListAsync(string tenantId, Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Drops the report of a job; does nothing when there is none.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="jobId">The job.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    ValueTask RemoveAsync(string tenantId, Guid sessionId, string jobId, CancellationToken cancellationToken = default);
}
