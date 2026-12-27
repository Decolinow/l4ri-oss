using Lari.AI.Core.Conversations.Domain;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Lari.AI.Runtime.Agents.Application;

// Instructions and effort that change mid-conversation, for a client that takes system messages between turns: the system field
// stays the one the conversation started with, so the cached prefix and the signed reasoning stay valid.
public sealed partial class InMemoryAgentRuntime
{
    private const string MidSystemServiceKey = "lari.system.mid_conversation";
    private const string MidEffortServiceKey = "lari.system.mid_effort";

    /// <summary>What the stored system records of a conversation say: the prompt it started with and the latest change.</summary>
    private sealed record ConversationSystem(
        ChatMessageRecord Base, string Text, string Key, string? Effort, string LatestKey, string? LatestEffort);

    private static bool Supports(IChatClient client, string serviceKey, string? modelId)
        => client.GetService(typeof(Func<string?, bool>), serviceKey) is Func<string?, bool> supports && supports(modelId);

    // A base older than the newest summary is dropped: the updates that followed it were summarized away, and the prefix changes anyway.
    private static ConversationSystem? ReadConversationSystem(IReadOnlyList<ChatMessageRecord> records)
    {
        var index = -1;
        for (var position = records.Count - 1; position >= 0 && index < 0; position--)
        {
            if (ChatMessageKinds.IsHistorySummary(records[position])) return null;
            if (IsKind(records[position], ChatMessageKinds.SystemBase)) index = position;
        }

        if (index < 0) return null;
        var first = records[index];
        var key = first.Metadata.GetValueOrDefault(ChatMessageKinds.SystemKeyKey) ?? string.Empty;
        var effort = first.Metadata.GetValueOrDefault(ChatMessageKinds.SystemEffortKey);
        var later = records.Skip(index + 1).Where(record => IsKind(record, ChatMessageKinds.SystemUpdate)).ToArray();
        return new ConversationSystem(
            first, first.Content ?? string.Empty, key, effort,
            later.Select(record => record.Metadata.GetValueOrDefault(ChatMessageKinds.SystemKeyKey)).LastOrDefault(value => value is not null) ?? key,
            later.Select(record => record.Metadata.GetValueOrDefault(ChatMessageKinds.SystemEffortKey)).LastOrDefault(value => value is not null) ?? effort);
    }

    private static bool IsKind(ChatMessageRecord record, string kind)
        => record.Metadata.TryGetValue(ChatMessageKinds.MetadataKey, out var value) && string.Equals(value, kind, StringComparison.Ordinal);

    // The template before substitution: a date placeholder is evaluated once per conversation instead of counting as a change.
    private static string SystemPromptKey(string template)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(template)));

    private async ValueTask StoreSystemRecordAsync(
        string kind, string text, string metadataKey, string metadataValue, string? effort,
        string tenantId, Guid sessionId, Guid runId, CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = kind, [metadataKey] = metadataValue };
        if (effort is { } name) metadata[ChatMessageKinds.SystemEffortKey] = name;
        await _messageStore!.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.System, DateTimeOffset.UtcNow)
        {
            TenantId = tenantId,
            Content = text,
            Metadata = metadata,
            RunId = runId
        }, cancellationToken);
    }

    private async ValueTask AddSystemUpdatesAsync(
        List<ChatMessage> messages, ConversationSystem state, string systemPrompt, string key, string? effort,
        string tenantId, Guid sessionId, Guid runId, CancellationToken cancellationToken)
    {
        // A change that compaction or the history cap removed from the request is sent again.
        var changed = messages.Any(message => message.Role == ChatRole.System && message.AdditionalProperties?.ContainsKey(ChatMessageKinds.SystemKeyKey) == true);
        var latestKey = state.LatestKey == state.Key || changed ? state.LatestKey : state.Key;
        if (key != latestKey)
        {
            var text = "The operator's instructions changed. From here on they are, in full:\n\n" + systemPrompt;
            messages.Add(new ChatMessage(ChatRole.System, text)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageKinds.SystemKeyKey] = key }
            });
            await StoreSystemRecordAsync(ChatMessageKinds.SystemUpdate, text, ChatMessageKinds.SystemKeyKey, key, null,
                tenantId, sessionId, runId, cancellationToken);
        }

        if (effort is null) return;
        var sent = messages.LastOrDefault(message => message.AdditionalProperties?.ContainsKey(ChatMessageKinds.SystemEffortKey) == true)
            ?.AdditionalProperties![ChatMessageKinds.SystemEffortKey]?.ToString() ?? state.Effort;
        if (effort == sent) return;
        messages.Add(new ChatMessage(ChatRole.System, string.Empty)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageKinds.SystemEffortKey] = effort }
        });
        await StoreSystemRecordAsync(ChatMessageKinds.SystemUpdate, string.Empty, ChatMessageKinds.SystemEffortKey, effort, effort,
            tenantId, sessionId, runId, cancellationToken);
    }
}
