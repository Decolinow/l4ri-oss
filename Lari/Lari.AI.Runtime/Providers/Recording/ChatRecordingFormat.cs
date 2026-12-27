using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Providers.Recording;

/// <summary>
/// The JSON Lines format of a recording: one object per model call with <c>index</c> (the order the call was made),
/// <c>request</c> (what a replay compares) and <c>response</c> (a <see cref="ChatResponse"/>).
/// </summary>
internal static class ChatRecordingFormat
{
    internal static JsonSerializerOptions Json => AIJsonUtilities.DefaultOptions;

    /// <summary>The redacted snapshot of a request. Identifiers, timestamps and provider properties are left out.</summary>
    public static JsonObject Request(IEnumerable<ChatMessage> messages, ChatOptions? options, ChatRecordingOptions recording)
    {
        var list = new JsonArray();
        foreach (var message in messages)
        {
            var contents = JsonSerializer.SerializeToNode<IList<AIContent>>(message.Contents, Json);
            Normalize(contents);
            list.Add((JsonNode)new JsonObject { ["role"] = message.Role.Value, ["contents"] = contents });
        }

        var tools = new JsonArray();
        foreach (var tool in options?.Tools ?? [])
        {
            tools.Add((JsonNode?)JsonValue.Create(tool.Name));
        }

        var request = new JsonObject
        {
            ["model"] = options?.ModelId,
            ["instructions"] = options?.Instructions,
            ["tools"] = tools,
            ["messages"] = list
        };
        return (JsonObject)ChatRecordingRedactor.Scrub(request, recording)!;
    }

    public static JsonNode Response(ChatResponse response, ChatRecordingOptions recording)
        => ChatRecordingRedactor.Scrub(JsonSerializer.SerializeToNode(response, Json), recording)!;

    /// <summary>Which part of the request differs, without quoting content; <c>null</c> when nothing differs.</summary>
    public static string? Difference(JsonObject recorded, JsonObject actual)
    {
        foreach (var part in new[] { "model", "instructions", "tools" })
        {
            if (!JsonNode.DeepEquals(recorded[part], actual[part]))
            {
                return $"the {part} changed";
            }
        }

        var before = recorded["messages"] as JsonArray ?? [];
        var now = actual["messages"] as JsonArray ?? [];
        for (var index = 0; index < Math.Min(before.Count, now.Count); index++)
        {
            if (!JsonNode.DeepEquals(before[index], now[index]))
            {
                return $"message {index} ({(string?)now[index]?["role"]}) changed";
            }
        }

        return before.Count == now.Count ? null : $"the message count changed from {before.Count} to {now.Count}";
    }

    private static void Normalize(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                Normalize(item);
            }

            return;
        }

        if (node is not JsonObject obj)
        {
            return;
        }

        obj.Remove("additionalProperties");
        obj.Remove("annotations");
        foreach (var name in obj.Select(pair => pair.Key).ToList())
        {
            if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && ChatRecordingRedactor.IsBase64Data(text))
            {
                obj[name] = ChatRecordingRedactor.Digest(text);
            }
            else
            {
                Normalize(obj[name]);
            }
        }
    }
}
