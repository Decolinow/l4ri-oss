using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Conversations.Domain;

/// <summary>
/// Marks a stored message that is part of what the model saw but was not typed by the person. The recalled-memory
/// block of a turn is stored with the turn, before the user message, so every later round and turn resends the same
/// prefix; clients that show the conversation hide these messages.
/// </summary>
public static class ChatMessageKinds
{
    /// <summary>On a spoken user message: its <c>InputOrigin</c> as a number.</summary>
    public const string InputOriginKey = "inputOrigin";

    /// <summary>On a spoken user message whose recording was kept: the media id of the audio.</summary>
    public const string VoiceAudioIdKey = "voiceAudioId";

    /// <summary>Metadata key that holds the kind of a stored message.</summary>
    public const string MetadataKey = "lari.message_kind";
    /// <summary>
    /// Metadata key of an assistant message whose answer broke off (the stream failed after text was shown): the value is <c>true</c>.
    /// The message holds the text that was shown; a client can offer to continue it.
    /// </summary>
    public const string InterruptedKey = "lari.interrupted";

    /// <summary>Whether the message is an answer that broke off before its end.</summary>
    public static bool IsInterrupted(ChatMessageRecord message)
        => message.Metadata.TryGetValue(InterruptedKey, out var value) && string.Equals(value, "true", StringComparison.Ordinal);

    /// <summary>
    /// Kind of the stored copy of the system prompt a conversation started with, kept when instructions change mid-conversation
    /// through system messages. Hidden from the history shown to the person.
    /// </summary>
    public const string SystemBase = "system_base";

    /// <summary>Kind of a system message added mid-conversation: new instructions or a new effort level. Hidden from the person.</summary>
    public const string SystemUpdate = "system_update";

    /// <summary>Metadata key of the system kinds: identifies the prompt, before substitution, that the message stands for.</summary>
    public const string SystemKeyKey = "lari.system_key";

    /// <summary>
    /// Metadata key of the system kinds, and additional-property key of a system message that only changes the effort level: a
    /// <see cref="Microsoft.Extensions.AI.ReasoningEffort"/> name.
    /// </summary>
    public const string SystemEffortKey = "lari.system.effort";

    /// <summary>Whether the message is one of the stored system kinds.</summary>
    public static bool IsSystemRecord(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && (string.Equals(kind, SystemBase, StringComparison.Ordinal) || string.Equals(kind, SystemUpdate, StringComparison.Ordinal));

    /// <summary>Metadata key of a message copied into a forked run: the id of the run it was copied from.</summary>
    public const string ForkedFromKey = "lari.forked_from";

    /// <summary>Kind of the message that carries recalled memories.</summary>
    public const string RecalledMemory = "recalled_memory";
    /// <summary>
    /// Kind of the message that tells the model the current date or time (see <c>AgentDefinition.TimeContext</c>). Stored with the
    /// turn, before the user message, and hidden from the history shown to the person.
    /// </summary>
    public const string TimeContext = "time_context";

    /// <summary>
    /// Kind of the message that carries what host modules know for certain at the start of a turn (see
    /// <c>ITurnFactsProvider</c>). Stored with the turn, before the user message, and hidden from the history shown to the person.
    /// </summary>
    public const string TurnFacts = "turn_facts";

    /// <summary>
    /// Kind of the message that asks for an answer short enough to listen to, added to a turn whose message was spoken. Stored with
    /// the turn, before the user message, and hidden from the history shown to the person.
    /// </summary>
    public const string SpokenReply = "spoken_reply";

    /// <summary>Kind of the stored copy of <see cref="Lari.AI.Core.Runs.Domain.AgentRunRequest.ModelContext"/>. Hidden from the person.</summary>
    public const string RequestContext = "request_context";

    /// <summary>Whether the message is what the host added to a turn for the model alone.</summary>
    public static bool IsRequestContext(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind) && string.Equals(kind, RequestContext, StringComparison.Ordinal);

    /// <summary>
    /// Kind of the message that tells the model about the media the user attached (references, never bytes). Stored with the turn,
    /// before the user message, and hidden from the history shown to the person.
    /// </summary>
    public const string MediaContext = "media_context";

    /// <summary>
    /// Kind of the stored summary that stands for the older part of the conversation. Later turns load it instead of the messages
    /// it covers. It is hidden from the history shown to the person, which keeps every message.
    /// </summary>
    public const string HistorySummary = "history_summary";

    /// <summary>
    /// Metadata key of a media context block: the ids of its images, comma separated, so that a later turn can send them again.
    /// </summary>
    public const string MediaImageIdsKey = "lari.media_image_ids";

    /// <summary>Metadata key of a history summary: the id of the newest message it covers.</summary>
    public const string HistoryCoveredThroughKey = "lari.history_covered_through";

    /// <summary>Whether the message is a stored summary of the older part of the conversation.</summary>
    public static bool IsHistorySummary(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && string.Equals(kind, HistorySummary, StringComparison.Ordinal);

    /// <summary>
    /// Metadata key of a stored recalled-memory block, and additional-property key of the message that carries it: a JSON array
    /// of the ids of the memories the block was built from, so a later turn can drop the block once one of them is deleted.
    /// </summary>
    public const string MemoryIdsKey = "lari.memory_ids";

    /// <summary>
    /// Metadata key of a stored recalled-memory block that quotes a memory private to an agent: that agent's scope, so that a later
    /// turn of the session answered by another agent leaves the block out.
    /// </summary>
    public const string MemoryScopeKey = "lari.memory_agent_scope";

    /// <summary>The ids stored with a recalled-memory block; empty when the record has none or the value is malformed.</summary>
    public static IReadOnlyList<string> MemoryIds(ChatMessageRecord message)
    {
        if (!message.Metadata.TryGetValue(MemoryIdsKey, out var json) || string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The kind of the message that carries a summary in place of older history, inside a model request: the one an in-run
    /// compaction builds, and the one the stored <see cref="HistorySummary"/> is sent as.
    /// </summary>
    public const string CompactionSummary = "compaction_summary";

    /// <summary>Whether the message carries the media references of a turn.</summary>
    public static bool IsMediaContext(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && string.Equals(kind, MediaContext, StringComparison.Ordinal);

    /// <summary>Whether the message carries the date or time given to the model for a turn.</summary>
    public static bool IsTimeContext(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && string.Equals(kind, TimeContext, StringComparison.Ordinal);

    /// <summary>Whether the message carries the server facts given to the model for a turn.</summary>
    public static bool IsTurnFacts(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && string.Equals(kind, TurnFacts, StringComparison.Ordinal);

    /// <summary>Whether the message asks for a reply to be listened to.</summary>
    public static bool IsSpokenReply(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && string.Equals(kind, SpokenReply, StringComparison.Ordinal);

    /// <summary>
    /// Whether the message is a block the model saw but the person did not write (recalled memory, time context, media references
    /// or a summary of older history).
    /// </summary>
    public static bool IsContextBlock(ChatMessageRecord message)
        => IsRecalledMemory(message) || IsTimeContext(message) || IsTurnFacts(message) || IsSpokenReply(message) || IsRequestContext(message) || IsMediaContext(message) || IsHistorySummary(message) || IsSystemRecord(message);

    /// <summary>Kind of a message a host module added to the session outside a run (see <c>IConversationMessagePublisher</c>).</summary>
    public const string Published = "published";

    /// <summary>Metadata key of a published message: the idempotency key the module gave (the job id).</summary>
    public const string CorrelationIdKey = "lari.correlation_id";

    /// <summary>Metadata key of the media a message carries: a JSON array of <see cref="MediaPart"/>.</summary>
    public const string MediaPartsKey = "mediaParts";

    /// <summary>Whether the message carries a recalled-memory block.</summary>
    public static bool IsRecalledMemory(ChatMessageRecord message)
        => message.Metadata.TryGetValue(MetadataKey, out var kind)
            && string.Equals(kind, RecalledMemory, StringComparison.Ordinal);
}

/// <summary>
/// A message of a chat session as stored.
/// </summary>
/// <param name="Id">Identifier of the message.</param>
/// <param name="SessionId">The session the message belongs to.</param>
/// <param name="Role">Who wrote the message.</param>
/// <param name="CreatedAt">When the message was created.</param>
public sealed record ChatMessageRecord(
    Guid Id,
    Guid SessionId,
    ChatRole Role,
    DateTimeOffset CreatedAt)
{
    /// <summary>
    /// The tenant that owns the message. History is read by session and tenant, so a message without a tenant
    /// (stored before this property existed) is not returned.
    /// </summary>
    public string? TenantId { get; init; }
    /// <summary>The text of the message; <c>null</c> when the message has only structured content.</summary>
    public string? Content { get; init; }
    /// <summary>
    /// The structured content of the message (text, tool calls, tool results and so on). Empty by default.
    /// </summary>
    public IReadOnlyList<AIContent> AIContents { get; init; } = Array.Empty<AIContent>();
    /// <summary>The run that produced the message; <c>null</c> for a message typed by the user.</summary>
    public Guid? RunId { get; init; }
    /// <summary>Free-form metadata. Empty by default.</summary>
    public Dictionary<string, string> Metadata { get; init; } = new();

    /// <summary>
    /// Assigned by the store when the message is added; strictly increasing within a session. 0 on rows written
    /// before the sequence existed. A value supplied by the caller is ignored.
    /// </summary>
    public long Sequence { get; init; }
}
