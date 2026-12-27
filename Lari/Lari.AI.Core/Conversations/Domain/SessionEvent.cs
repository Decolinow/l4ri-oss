namespace Lari.AI.Core.Conversations.Domain;

/// <summary>The kinds of event the session channel delivers.</summary>
public static class SessionEventTypes
{
    /// <summary>An assistant message was added to the session outside a run.</summary>
    public const string MessageAppended = "MessageAppended";
    /// <summary>A job reported progress.</summary>
    public const string MediaJobProgress = "MediaJobProgress";
    /// <summary>A run of the conversation started, so another screen showing it can follow it.</summary>
    public const string RunStarted = "RunStarted";
}

/// <summary>A run that started on a conversation.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Input">What the person sent, clipped to a preview.</param>
public sealed record SessionRunStart(Guid RunId, string Input);

/// <summary>
/// An event of one conversation, raised by <see cref="Ports.IConversationMessagePublisher"/> after the message is stored or the progress is
/// recorded, or by the host when a run starts. Exactly one of <see cref="Message"/>, <see cref="Progress"/> and <see cref="Run"/> is set,
/// matching <see cref="Type"/>.
/// </summary>
/// <param name="Type">One of <see cref="SessionEventTypes"/>.</param>
/// <param name="TenantId">The tenant of the session.</param>
/// <param name="UserId">The user the event is for (the owner the publisher checked).</param>
/// <param name="SessionId">The session.</param>
/// <param name="Message">The stored message, for <see cref="SessionEventTypes.MessageAppended"/>.</param>
/// <param name="Progress">The progress update, for <see cref="SessionEventTypes.MediaJobProgress"/>.</param>
public sealed record SessionEvent(
    string Type,
    string TenantId,
    string UserId,
    Guid SessionId,
    ChatMessageRecord? Message = null,
    MediaJobProgressUpdate? Progress = null)
{
    /// <summary>The run, for <see cref="SessionEventTypes.RunStarted"/>.</summary>
    public SessionRunStart? Run { get; init; }
}

/// <summary>How an append ended.</summary>
public enum ConversationAppendStatus
{
    /// <summary>The message was stored and an event was raised.</summary>
    Appended,
    /// <summary>A message with the same correlation id already exists in the session; nothing was stored or raised.</summary>
    AlreadyAppended,
    /// <summary>The session does not exist for the tenant, or it is not the user's. Both look the same.</summary>
    SessionNotFound
}

/// <summary>The result of <see cref="Ports.IConversationMessagePublisher.AppendAssistantMessageAsync"/>.</summary>
/// <param name="Status">How the call ended.</param>
/// <param name="MessageId">The stored message; null when the session was not found.</param>
/// <param name="Sequence">The cursor of the stored message in its session; 0 when the session was not found.</param>
public sealed record ConversationAppendResult(ConversationAppendStatus Status, Guid? MessageId = null, long Sequence = 0);

/// <summary>How a progress report ended.</summary>
public enum ConversationProgressStatus
{
    /// <summary>The report was recorded and delivered.</summary>
    Published,
    /// <summary>The session does not exist for the tenant, or it is not the user's.</summary>
    SessionNotFound
}

/// <summary>The result of <see cref="Ports.IConversationMessagePublisher.PublishProgressAsync"/>.</summary>
/// <param name="Status">How the call ended.</param>
/// <param name="Revision">The revision given to the report; 0 when the session was not found.</param>
public sealed record ConversationProgressResult(ConversationProgressStatus Status, long Revision = 0);
