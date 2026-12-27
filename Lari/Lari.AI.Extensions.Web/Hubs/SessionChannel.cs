using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.AspNetCore.SignalR;

namespace Lari.AI.Api.Hubs;

/// <summary>The client method that carries session events (the run hub keeps <c>OnEvent</c> for run events).</summary>
public static class SessionChannel
{
    /// <summary>Name of the client method: <c>OnSessionEvent(payload)</c>.</summary>
    public const string ClientMethod = "OnSessionEvent";

    /// <summary>The SignalR group that holds the connections following one conversation.</summary>
    /// <param name="tenantId">The tenant of the session.</param>
    /// <param name="sessionId">The session.</param>
    public static string GroupName(string tenantId, Guid sessionId) => $"lari-session:{tenantId}:{sessionId:N}";
}

/// <summary>
/// A published message as the clients see it: the shape of one item of <c>GET api/lari/sessions/{id}/history</c>, so one mapping reads both. The
/// media parts are written in the stored form (camelCase, lower-case <c>kind</c> and <c>state</c>), whatever naming the host's serializer uses.
/// </summary>
/// <param name="Id">The message id.</param>
/// <param name="Role">Always <c>assistant</c> for a published message.</param>
/// <param name="Content">The text.</param>
/// <param name="CreatedAt">When the message was stored.</param>
/// <param name="RunId">The run that produced the message; null for a published message.</param>
/// <param name="Sequence">The message's cursor in its session.</param>
/// <param name="CorrelationId">The idempotency key the module gave (the job id); null for a message that was not published.</param>
/// <param name="MediaParts">The files the message carries, or null.</param>
public sealed record SessionMessageWire(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("runId")] Guid? RunId,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("correlationId")] string? CorrelationId,
    [property: JsonPropertyName("mediaParts")] JsonElement? MediaParts)
{
    /// <summary>The correlation id of a stored message, or null.</summary>
    /// <param name="message">The stored message.</param>
    public static string? CorrelationOf(ChatMessageRecord message)
        => message.Metadata.TryGetValue(ChatMessageKinds.CorrelationIdKey, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>The input origin of a stored spoken message as a number, or null for a typed one.</summary>
    /// <param name="message">The stored message.</param>
    public static int? InputOriginOf(ChatMessageRecord message)
        => message.Metadata.TryGetValue(ChatMessageKinds.InputOriginKey, out var value) && int.TryParse(value, out var origin) && origin != 0
            ? origin
            : null;

    /// <summary>The media id of the recording of a stored spoken message, or null.</summary>
    /// <param name="message">The stored message.</param>
    public static string? VoiceAudioIdOf(ChatMessageRecord message)
        => message.Metadata.GetValueOrDefault(ChatMessageKinds.VoiceAudioIdKey);

    /// <summary>
    /// The valid media parts of a stored message as a JSON array, or null when it has none. A malformed value is left out, never an error: one bad
    /// row must not break a history.
    /// </summary>
    /// <param name="message">The stored message.</param>
    public static JsonElement? MediaPartsOf(ChatMessageRecord message)
    {
        if (!message.Metadata.TryGetValue(ChatMessageKinds.MediaPartsKey, out var json))
        {
            return null;
        }

        var parts = MediaPart.Parse(json);
        if (parts.Count == 0)
        {
            return null;
        }

        using var document = JsonDocument.Parse(MediaPart.Serialize(parts));
        return document.RootElement.Clone();
    }

    /// <summary>Projects a stored message.</summary>
    /// <param name="message">The stored message.</param>
    public static SessionMessageWire From(ChatMessageRecord message)
        => new(
            message.Id,
            message.Role == Microsoft.Extensions.AI.ChatRole.User ? "user" : "assistant",
            message.Content ?? string.Empty,
            message.CreatedAt,
            message.RunId,
            message.Sequence,
            CorrelationOf(message),
            MediaPartsOf(message));
}

/// <summary>
/// The payload of <c>OnSessionEvent</c>: <c>MessageAppended</c> carries a message, <c>MediaJobProgress</c> carries a progress report and
/// <c>RunStarted</c> carries the run a client can follow with <c>SubscribeRun</c>.
/// </summary>
/// <param name="Type">One of <see cref="SessionEventTypes"/>.</param>
/// <param name="SessionId">The session.</param>
/// <param name="Message">The message, for <c>MessageAppended</c>.</param>
/// <param name="Progress">The progress, for <c>MediaJobProgress</c>.</param>
public sealed record SessionEventWire(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("sessionId")] Guid SessionId,
    [property: JsonPropertyName("message")] SessionMessageWire? Message = null,
    [property: JsonPropertyName("progress")] SessionProgressWire? Progress = null)
{
    /// <summary>The run, for <c>RunStarted</c>; left out of the other events.</summary>
    [JsonPropertyName("run")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionRunWire? Run { get; init; }

    /// <summary>Projects an event.</summary>
    /// <param name="sessionEvent">The event raised by the publisher.</param>
    public static SessionEventWire From(SessionEvent sessionEvent)
        => new(
            sessionEvent.Type,
            sessionEvent.SessionId,
            sessionEvent.Message is { } message ? SessionMessageWire.From(message) : null,
            sessionEvent.Progress is { } progress ? SessionProgressWire.From(progress) : null)
        {
            Run = sessionEvent.Run is { } run ? new SessionRunWire(run.RunId, run.Input) : null
        };
}

/// <summary>A started run as the clients see it.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Input">What the person sent, clipped to a preview.</param>
public sealed record SessionRunWire(
    [property: JsonPropertyName("runId")] Guid RunId,
    [property: JsonPropertyName("input")] string Input);

/// <summary>A progress report as the clients see it.</summary>
/// <param name="JobId">The job.</param>
/// <param name="Stage">The phase, in the host's words.</param>
/// <param name="Percent">0 to 100 when known.</param>
/// <param name="Message">A short note for the user.</param>
/// <param name="State"><c>running</c>, <c>succeeded</c>, <c>failed</c> or <c>canceled</c>.</param>
/// <param name="Revision">Strictly increasing per job; a client ignores a lower one.</param>
/// <param name="At">When the report was published.</param>
public sealed record SessionProgressWire(
    [property: JsonPropertyName("jobId")] string JobId,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("percent")] int? Percent,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("at")] DateTimeOffset At)
{
    /// <summary>Projects an update.</summary>
    /// <param name="update">The update.</param>
    public static SessionProgressWire From(MediaJobProgressUpdate update)
        => new(update.Progress.JobId, update.Progress.Stage, update.Progress.Percent, update.Progress.Message, update.Progress.State, update.Revision, update.At);
}

/// <summary>
/// The default <see cref="ISessionEventSink"/>: sends each event to the SignalR group of its session, whose members are the connections that
/// called <c>SubscribeSession</c>. It reaches only the connections of this process; with several replicas and no SignalR backplane a client
/// on another replica gets the message from the history instead (see the conversation publisher guide).
/// </summary>
public sealed class HubSessionEventSink : ISessionEventSink
{
    private readonly IHubContext<AgentRunHub> _hub;

    /// <summary>Creates the sink over the run hub.</summary>
    /// <param name="hub">The hub context.</param>
    public HubSessionEventSink(IHubContext<AgentRunHub> hub) => _hub = hub;

    /// <inheritdoc />
    public async ValueTask PublishAsync(SessionEvent sessionEvent, CancellationToken cancellationToken = default)
        => await _hub.Clients.Group(SessionChannel.GroupName(sessionEvent.TenantId, sessionEvent.SessionId))
            .SendAsync(SessionChannel.ClientMethod, SessionEventWire.From(sessionEvent), cancellationToken);
}

/// <summary>What the history route and the session channel show of a stored message.</summary>
public static class SessionHistory
{
    /// <summary>True for an assistant message a host module published (see <c>IConversationMessagePublisher</c>): the only kind the session channel replays.</summary>
    /// <param name="message">The stored message.</param>
    public static bool IsPublished(ChatMessageRecord message)
        => message.Role == Microsoft.Extensions.AI.ChatRole.Assistant
            && message.Metadata.TryGetValue(ChatMessageKinds.MetadataKey, out var kind)
            && string.Equals(kind, ChatMessageKinds.Published, StringComparison.Ordinal)
            && IsVisible(message);

    /// <summary>
    /// True for a user or assistant message that has something to show: recalled-memory blocks and empty messages are left out. An assistant
    /// message with no text is kept when it carries content parts (a pending approval) or media (a published result with no caption).
    /// </summary>
    /// <param name="message">The stored message.</param>
    public static bool IsVisible(ChatMessageRecord message)
    {
        if (ChatMessageKinds.IsContextBlock(message))
        {
            return false;
        }

        if (message.Role == Microsoft.Extensions.AI.ChatRole.Assistant)
        {
            return !string.IsNullOrWhiteSpace(message.Content)
                || message.AIContents.Count > 0
                || SessionMessageWire.MediaPartsOf(message) is not null;
        }

        return message.Role == Microsoft.Extensions.AI.ChatRole.User
            && (!string.IsNullOrWhiteSpace(message.Content) || SessionMessageWire.MediaPartsOf(message) is not null);
    }
}
