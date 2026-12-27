using System.Text.Json;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Replaces, in the history that is sent to the model again, the results of the memory tools that quote a memory that no longer exists. A
/// <c>search_memory</c> or <c>save_memory</c> result is stored with the conversation and holds the text of the memory; without this the
/// text of a deleted memory would come back with every later turn.
/// </summary>
internal static class MemoryToolResultTombstone
{
    /// <summary>What a result that quoted a deleted memory says instead.</summary>
    internal const string Placeholder = "[memory tool result left out: a memory it quoted was deleted]";

    private static readonly HashSet<string> MemoryToolNames = new(StringComparer.Ordinal) { "search_memory", "save_memory", "update_memory" };

    /// <summary>
    /// Walks the messages, finds the results of the memory tools and replaces each one that names a memory <paramref name="isRecallable"/>
    /// reports gone. The answer per memory id is asked once. Returns the number of results replaced. Only the content item in the message
    /// is replaced, never the stored record.
    /// </summary>
    internal static async ValueTask<int> ApplyAsync(
        IReadOnlyList<ChatMessage> messages,
        Func<string, ValueTask<bool>> isRecallable,
        CancellationToken cancellationToken)
    {
        var memoryCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                if (MemoryToolNames.Contains(call.Name))
                {
                    memoryCalls.Add(call.CallId);
                }
            }
        }

        if (memoryCalls.Count == 0)
        {
            return 0;
        }

        var answers = new Dictionary<string, bool>(StringComparer.Ordinal);
        var replaced = HideSuperseded(messages, memoryCalls);
        foreach (var message in messages)
        {
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is not FunctionResultContent result || !memoryCalls.Contains(result.CallId))
                {
                    continue;
                }

                var gone = false;
                foreach (var memoryId in MemoryIdsOf(result.Result))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!answers.TryGetValue(memoryId, out var recallable))
                    {
                        recallable = await isRecallable(memoryId);
                        answers[memoryId] = recallable;
                    }

                    gone |= !recallable;
                }

                if (gone)
                {
                    message.Contents[index] = new FunctionResultContent(result.CallId, Placeholder);
                    replaced++;
                }
            }
        }

        return replaced;
    }

    /// <summary>What a result or recalled block says when a memory it quoted was changed afterwards.</summary>
    internal const string ChangedPlaceholder =
        "[left out: a memory quoted here was changed later; call search_memory for the current text]";

    // A memory changed with update_memory makes every earlier quote of it stale: tool results and recalled-memory blocks that
    // come before the change are replaced. The change itself and what follows it are kept.
    private static int HideSuperseded(IReadOnlyList<ChatMessage> messages, HashSet<string> memoryCalls)
    {
        var updateCalls = messages
            .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
            .Where(call => call.Name == "update_memory")
            .Select(call => call.CallId)
            .ToHashSet(StringComparer.Ordinal);
        if (updateCalls.Count == 0)
        {
            return 0;
        }

        var changedLater = new HashSet<string>(StringComparer.Ordinal);
        var replaced = 0;
        for (var at = messages.Count - 1; at >= 0; at--)
        {
            var message = messages[at];
            for (var index = message.Contents.Count - 1; index >= 0; index--)
            {
                if (message.Contents[index] is not FunctionResultContent result || !memoryCalls.Contains(result.CallId))
                {
                    continue;
                }

                var ids = MemoryIdsOf(result.Result);
                if (ids.Any(changedLater.Contains))
                {
                    message.Contents[index] = new FunctionResultContent(result.CallId, ChangedPlaceholder);
                    replaced++;
                }

                if (updateCalls.Contains(result.CallId) && Succeeded(result.Result))
                {
                    changedLater.UnionWith(ids);
                }
            }

            if (changedLater.Count == 0 || !MemoryContextInjector.PresentMemoryIds([message]).Any(changedLater.Contains))
            {
                continue;
            }

            // The recalled block: a message of its own, or the result of the recall the runtime records as a call.
            if (message.Contents is [TextContent])
            {
                message.Contents[0] = new TextContent(ContextBudgetManager.MemoryContextMarker + "\n" + ChangedPlaceholder);
                replaced++;
            }
            else if (message.Contents is [FunctionResultContent recalled] && !Equals(recalled.Result, ChangedPlaceholder))
            {
                message.Contents[0] = new FunctionResultContent(recalled.CallId, ChangedPlaceholder);
                replaced++;
            }
        }

        return replaced;
    }

    private static bool Succeeded(object? result)
    {
        var text = result is JsonElement element ? element.ToString() : result as string;
        if (text is null || !text.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var parsed = JsonDocument.Parse(text);
            return parsed.RootElement.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>What a result that quoted a memory private to another agent says instead.</summary>
    internal const string OtherAgentPlaceholder = "[memory tool result left out: it quoted a private memory of another agent]";

    /// <summary>
    /// Replaces every memory tool result that names an <c>agentScope</c> other than <paramref name="readerScope"/>, so a session
    /// that changes agent does not carry one agent's private memories to the next. Returns the number replaced.
    /// </summary>
    internal static int HideOtherAgents(IReadOnlyList<ChatMessage> messages, string? readerScope)
    {
        var memoryCalls = messages
            .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
            .Where(call => MemoryToolNames.Contains(call.Name))
            .Select(call => call.CallId)
            .ToHashSet(StringComparer.Ordinal);
        var replaced = 0;
        foreach (var message in messages)
        {
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is FunctionResultContent result && memoryCalls.Contains(result.CallId)
                    && StringValuesOf(result.Result, "agentScope").Any(scope => !MemoryVisibility.IsVisible(scope, readerScope)))
                {
                    message.Contents[index] = new FunctionResultContent(result.CallId, OtherAgentPlaceholder);
                    replaced++;
                }
            }
        }

        return replaced;
    }

    /// <summary>The <c>memoryId</c> values anywhere in the JSON of a tool result; none for a result that is not JSON.</summary>
    internal static IReadOnlyList<string> MemoryIdsOf(object? result) => StringValuesOf(result, "memoryId");

    private static IReadOnlyList<string> StringValuesOf(object? result, string name)
    {
        JsonDocument? parsed = null;
        try
        {
            JsonElement root;
            switch (result)
            {
                case JsonElement element:
                    root = element;
                    break;
                case string text when text.Length > 0 && text[0] is '{' or '[':
                    parsed = JsonDocument.Parse(text);
                    root = parsed.RootElement;
                    break;
                default:
                    return [];
            }

            var ids = new List<string>();
            Collect(root, name, ids);
            return ids;
        }
        catch (JsonException)
        {
            return [];
        }
        finally
        {
            parsed?.Dispose();
        }
    }

    private static void Collect(JsonElement element, string name, List<string> ids)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String
                        && property.Value.GetString() is { Length: > 0 } id
                        && !ids.Contains(id))
                    {
                        ids.Add(id);
                    }
                    else
                    {
                        Collect(property.Value, name, ids);
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item, name, ids);
                }

                break;
        }
    }
}
