using Lari.AI.Core.Conversations.Domain;

namespace Lari.AI.Core.Conversations.Ports;

/// <summary>
/// How a host module puts the result of a long job into a conversation, outside any run: an assistant message that can carry media, and
/// progress reports. The chat does not depend on the module; it reads the message from the history or from the session channel.
/// </summary>
public interface IConversationMessagePublisher
{
    /// <summary>The longest message text.</summary>
    public const int MaxContentLength = 8_000;
    /// <summary>The most media parts of one message.</summary>
    public const int MaxMediaParts = 8;
    /// <summary>The longest correlation id.</summary>
    public const int MaxCorrelationIdLength = 128;

    /// <summary>
    /// Adds an assistant message to a session. Idempotent per (session, <paramref name="correlationId"/>): the same pair never stores two
    /// messages, and a repeated call raises no second event. The session must exist for <paramref name="tenantId"/> and belong to
    /// <paramref name="userId"/>; otherwise <see cref="ConversationAppendStatus.SessionNotFound"/>, which does not tell the two apart.
    /// The publisher does not check that a media id exists. Throws <see cref="ArgumentException"/> for a blank id, a blank correlation id, a
    /// value over its limit, or a message with neither text nor media.
    /// </summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="userId">The user who owns the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="content">The message text (may be empty when there is at least one media part).</param>
    /// <param name="mediaParts">The files the message carries, or null.</param>
    /// <param name="correlationId">The idempotency key; use the job id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<ConversationAppendResult> AppendAssistantMessageAsync(
        string tenantId,
        string userId,
        Guid sessionId,
        string content,
        IReadOnlyList<MediaPart>? mediaParts,
        string correlationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports the progress of a job to the open chat of the session. Progress is not stored in the conversation. The same ownership rule as
    /// <see cref="AppendAssistantMessageAsync"/> applies. Throws <see cref="ArgumentException"/> for a blank job id or stage, an unknown
    /// state, a percent outside 0 to 100, or a value over its limit.
    /// </summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="userId">The user who owns the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="progress">The report.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<ConversationProgressResult> PublishProgressAsync(
        string tenantId,
        string userId,
        Guid sessionId,
        MediaJobProgress progress,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Receives the events a publisher raises, to deliver them to open chats. The default sink sends to the SignalR group of the session; a host
/// can register others (a distributed bus). A failure of a sink is logged by the publisher and never fails the call that raised the event.
/// </summary>
public interface ISessionEventSink
{
    /// <summary>Delivers one event.</summary>
    /// <param name="sessionEvent">The event.</param>
    /// <param name="cancellationToken">Cancels the delivery.</param>
    ValueTask PublishAsync(SessionEvent sessionEvent, CancellationToken cancellationToken = default);
}
