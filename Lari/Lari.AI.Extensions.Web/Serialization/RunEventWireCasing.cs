using System.Text.Json;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Api.Serialization;

/// <summary>
/// Gives the <c>Data</c> keys of a run event one casing (camelCase) on every wire route: the live hub, the durable history
/// replay, the polled events route and the session history. The stored event keeps the key casing of the code that published it
/// (a typed record writes PascalCase, an anonymous object whatever it declares) and the durable stores bring it back as a
/// <see cref="JsonElement"/>, which the JSON serializers write verbatim; a typed <c>Data</c> on the live path is renamed by the
/// serializer's naming policy. Only the first level is renamed: nested objects can hold caller data (tool arguments, results)
/// whose keys must not change.
/// </summary>
public static class RunEventWireCasing
{
    /// <summary>Returns the event with its first-level <c>Data</c> keys in camelCase; an event without data is returned as is.</summary>
    public static AgentRunEvent Normalize(AgentRunEvent runEvent)
        => runEvent.Data is null ? runEvent : runEvent with { Data = CamelCaseKeys(runEvent.Data) };

    /// <summary>Normalizes every event of the list (see <see cref="Normalize(AgentRunEvent)"/>) into a new list, in order.</summary>
    public static IReadOnlyList<AgentRunEvent> Normalize(IReadOnlyList<AgentRunEvent> events)
        => events.Select(Normalize).ToList();

    /// <summary>Renames the first-level keys of a JSON object or <c>string</c>-keyed dictionary to camelCase (only the first character is lowered, and only when it is upper case); any other value, or a map whose keys are already camelCase, is returned unchanged. Nested values are never touched.</summary>
    public static object? CamelCaseKeys(object? data)
    {
        switch (data)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                if (!element.EnumerateObject().Any(property => NeedsRename(property.Name)))
                {
                    return data;
                }

                var renamed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    renamed[ToCamelCase(property.Name)] = property.Value.Clone();
                }

                return renamed;
            case IDictionary<string, object?> dictionary when dictionary.Keys.Any(NeedsRename):
                return dictionary.ToDictionary(pair => ToCamelCase(pair.Key), pair => pair.Value, StringComparer.Ordinal);
            default:
                return data;
        }
    }

    private static bool NeedsRename(string key) => key.Length > 0 && char.IsUpper(key[0]);

    private static string ToCamelCase(string key) => NeedsRename(key) ? char.ToLowerInvariant(key[0]) + key[1..] : key;
}
