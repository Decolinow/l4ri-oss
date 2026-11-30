using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// The arguments of a tool call as they are sent back in the history, in one canonical form. A stored conversation is read back from
/// a database that does not keep the exact JSON the model produced (PostgreSQL jsonb reorders the keys of an object and rewrites
/// numbers, MongoDB keeps a number as int, long or double), and the prompt cache matches bytes: a call replayed differently from
/// how the earlier request sent it ends the shared prefix there. Sorting the keys (ordinal) and writing numbers one way, on every
/// request, makes the replay equal to the first send whatever the store did. The model still receives the same data.
/// </summary>
internal static class AnthropicToolInput
{
    public static JsonNode Canonical(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return new JsonObject();
        return Canonical(JsonSerializer.SerializeToNode(arguments)) ?? new JsonObject();
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject properties => new JsonObject(properties
            .OrderBy(property => property.Key, StringComparer.Ordinal)
            .Select(property => KeyValuePair.Create(property.Key, Canonical(property.Value)))),
        JsonArray items => new JsonArray(items.Select(Canonical).ToArray()),
        JsonValue value => CanonicalValue(value),
        _ => null
    };

    private static JsonNode? CanonicalValue(JsonValue value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        var element = document.RootElement;
        if (element.ValueKind != JsonValueKind.Number) return JsonNode.Parse(element.GetRawText());
        var raw = element.GetRawText();
        // Integers keep their digits (also beyond the range of a long); any other number is its shortest round-trip double.
        if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0) return JsonNode.Parse(raw);
        var number = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        return number == Math.Floor(number) && Math.Abs(number) < 1e15
            ? JsonValue.Create((long)number)
            : JsonValue.Create(number);
    }
}
