using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Conversations.Domain;

/// <summary>
/// Marks a stored message that is part of what the model saw but was not typed by the person. The recalled-memory
/// block of a turn is stored with the turn, before the user message, so every later round and turn resends the same
/// prefix; clients that show the conversation hide these messages.
/// </summary>
public static class ChatMessageKinds
{
    /// <summary>Metadata key that holds the kind of a stored message.</summary>
    public const string MetadataKey = "lari.message_kind";
    /// <summary>Kind of the message that carries recalled memories.</summary>
    public const string RecalledMemory = "recalled_memory";

    /// <summary>
    /// Metadata key of a stored recalled-memory block, and additional-property key of the message that carries it: a JSON array
    /// of the ids of the memories the block was built from, so a later turn can drop the block once one of them is deleted.
    /// </summary>
    public const string MemoryIdsKey = "lari.memory_ids";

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
    /// The in-run summary a compaction puts in place of dropped history. It is a user message, never persisted:
    /// compaction is recomputed from the stored history at the start of each turn.
    /// </summary>
    public const string CompactionSummary = "compaction_summary";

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
