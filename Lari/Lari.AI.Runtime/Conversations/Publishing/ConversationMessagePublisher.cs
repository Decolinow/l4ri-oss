using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Conversations.Publishing;

/// <summary>
/// The default <see cref="IConversationMessagePublisher"/>: it checks that the session is the user's, stores the message through
/// <see cref="IChatMessageStore.AddIfAbsentAsync"/> under an id derived from (session, correlation id), and hands the event to every
/// <see cref="ISessionEventSink"/>. Progress goes to the <see cref="SessionProgressTracker"/> first, so a subscriber that arrives later still
/// sees it.
/// </summary>
public sealed class ConversationMessagePublisher : IConversationMessagePublisher
{
    private readonly IChatSessionStore _sessions;
    private readonly IChatMessageStore _messages;
    private readonly SessionProgressTracker _progress;
    private readonly IReadOnlyList<ISessionEventSink> _sinks;
    private readonly TimeProvider _clock;
    private readonly ILogger<ConversationMessagePublisher>? _logger;

    /// <summary>Creates the publisher.</summary>
    /// <param name="sessions">Store of the sessions, read for the ownership check.</param>
    /// <param name="messages">Store of the messages.</param>
    /// <param name="progress">Holds the newest progress of each job.</param>
    /// <param name="sinks">Where events are delivered; none is allowed (the message is still stored).</param>
    /// <param name="clock">The clock; defaults to the system clock.</param>
    /// <param name="logger">Optional logger for a failed delivery.</param>
    public ConversationMessagePublisher(
        IChatSessionStore sessions,
        IChatMessageStore messages,
        SessionProgressTracker progress,
        IEnumerable<ISessionEventSink>? sinks = null,
        TimeProvider? clock = null,
        ILogger<ConversationMessagePublisher>? logger = null)
    {
        _sessions = sessions;
        _messages = messages;
        _progress = progress;
        _sinks = (sinks ?? []).ToArray();
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// The id of the message published for a correlation id: a version 5 style UUID of the session id and the correlation id. The same pair always
    /// gives the same id, so the store's unique key makes the append idempotent; a different session gives a different id.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="correlationId">The idempotency key.</param>
    public static Guid MessageIdFor(Guid sessionId, string correlationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"lari.published-message|{sessionId:N}|{correlationId}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    /// <inheritdoc />
    public async Task<ConversationAppendResult> AppendAssistantMessageAsync(
        string tenantId,
        string userId,
        Guid sessionId,
        string content,
        IReadOnlyList<MediaPart>? mediaParts,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("The session id is required.", nameof(sessionId));
        }

        if (correlationId.Length > IConversationMessagePublisher.MaxCorrelationIdLength)
        {
            throw new ArgumentException($"The correlation id can have at most {IConversationMessagePublisher.MaxCorrelationIdLength} characters.", nameof(correlationId));
        }

        content ??= string.Empty;
        if (content.Length > IConversationMessagePublisher.MaxContentLength)
        {
            throw new ArgumentException($"The message can have at most {IConversationMessagePublisher.MaxContentLength} characters.", nameof(content));
        }

        var parts = ValidateParts(mediaParts);
        if (string.IsNullOrWhiteSpace(content) && parts.Count == 0)
        {
            throw new ArgumentException("A message needs text or at least one media part.", nameof(content));
        }

        if (!await OwnsSessionAsync(tenantId, userId, sessionId, cancellationToken))
        {
            return new ConversationAppendResult(ConversationAppendStatus.SessionNotFound);
        }

        var metadata = new Dictionary<string, string>
        {
            [ChatMessageKinds.MetadataKey] = ChatMessageKinds.Published,
            [ChatMessageKinds.CorrelationIdKey] = correlationId
        };
        if (parts.Count > 0)
        {
            metadata[ChatMessageKinds.MediaPartsKey] = MediaPart.Serialize(parts);
        }

        var record = new ChatMessageRecord(MessageIdFor(sessionId, correlationId), sessionId, ChatRole.Assistant, _clock.GetUtcNow())
        {
            TenantId = tenantId,
            Content = content,
            Metadata = metadata
        };
        var added = await _messages.AddIfAbsentAsync(record, cancellationToken);
        if (!added.Created)
        {
            return new ConversationAppendResult(ConversationAppendStatus.AlreadyAppended, added.Message.Id, added.Message.Sequence);
        }

        // The result is delivered: the progress card of the job has nothing left to say.
        await _progress.RemoveAsync(tenantId, sessionId, correlationId, cancellationToken);
        await DeliverAsync(
            new SessionEvent(SessionEventTypes.MessageAppended, tenantId, userId, sessionId, Message: added.Message),
            cancellationToken);
        return new ConversationAppendResult(ConversationAppendStatus.Appended, added.Message.Id, added.Message.Sequence);
    }

    /// <inheritdoc />
    public async Task<ConversationProgressResult> PublishProgressAsync(
        string tenantId,
        string userId,
        Guid sessionId,
        MediaJobProgress progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrWhiteSpace(progress.JobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(progress.Stage);
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("The session id is required.", nameof(sessionId));
        }

        if (progress.JobId.Length > MediaJobProgress.MaxIdLength || progress.Stage.Length > MediaJobProgress.MaxIdLength)
        {
            throw new ArgumentException($"The job id and the stage can have at most {MediaJobProgress.MaxIdLength} characters.", nameof(progress));
        }

        if (progress.Message is { Length: > MediaJobProgress.MaxMessageLength })
        {
            throw new ArgumentException($"The progress message can have at most {MediaJobProgress.MaxMessageLength} characters.", nameof(progress));
        }

        if (progress.Percent is < 0 or > 100)
        {
            throw new ArgumentException("The percent must be between 0 and 100.", nameof(progress));
        }

        if (!MediaJobStates.IsKnown(progress.State))
        {
            throw new ArgumentException("The state must be running, succeeded, failed or canceled.", nameof(progress));
        }

        if (!await OwnsSessionAsync(tenantId, userId, sessionId, cancellationToken))
        {
            return new ConversationProgressResult(ConversationProgressStatus.SessionNotFound);
        }

        var update = await _progress.SetAsync(tenantId, sessionId, progress, cancellationToken);
        await DeliverAsync(
            new SessionEvent(SessionEventTypes.MediaJobProgress, tenantId, userId, sessionId, Progress: update),
            cancellationToken);
        return new ConversationProgressResult(ConversationProgressStatus.Published, update.Revision);
    }

    private async Task<bool> OwnsSessionAsync(string tenantId, string userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await _sessions.GetAsync(sessionId, tenantId, cancellationToken);
        return session is not null
            && session.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(session.UserId) || session.UserId.Equals(userId, StringComparison.Ordinal));
    }

    private static List<MediaPart> ValidateParts(IReadOnlyList<MediaPart>? mediaParts)
    {
        var parts = mediaParts?.Where(part => part is not null).ToList() ?? [];
        if (parts.Count > IConversationMessagePublisher.MaxMediaParts)
        {
            throw new ArgumentException($"A message can carry at most {IConversationMessagePublisher.MaxMediaParts} media parts.", nameof(mediaParts));
        }

        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part.MediaId) || string.IsNullOrWhiteSpace(part.ContentType)
                || part.SizeBytes < 0 || part.ExpiresAt == default)
            {
                throw new ArgumentException("Every media part needs a media id, a content type, a size and an expiry.", nameof(mediaParts));
            }
        }

        return parts;
    }

    private async Task DeliverAsync(SessionEvent sessionEvent, CancellationToken cancellationToken)
    {
        foreach (var sink in _sinks)
        {
            try
            {
                await sink.PublishAsync(sessionEvent, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The message is already stored: a client that missed the event finds it in the history.
                _logger?.LogWarning(exception, "A session event sink failed to deliver a {EventType} event.", sessionEvent.Type);
            }
        }
    }
}
