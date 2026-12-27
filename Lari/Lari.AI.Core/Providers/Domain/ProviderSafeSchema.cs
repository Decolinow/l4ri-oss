using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Core.Providers.Domain;

/// <summary>The structured-output dialect a provider accepts.</summary>
public enum ProviderSchemaDialect
{
    /// <summary>Anthropic: no numeric or string bounds, <c>minItems</c> only 0 or 1, no <c>maxItems</c>, <c>additionalProperties</c> only false, no <c>oneOf</c> or <c>not</c>, <c>nullable</c> rewritten as a null branch.</summary>
    Anthropic,

    /// <summary>Gemini: the string bounds (<c>minLength</c>, <c>maxLength</c>) are dropped by the service.</summary>
    Gemini
}

/// <summary>
/// Turns a JSON Schema into the form that is sent to a model provider's structured output. The caller keeps the full schema and
/// validates every answer against it, so the bounds are still enforced; the provider only gets the keywords it accepts (an
/// unsupported one makes Anthropic answer HTTP 400, and Gemini silently ignores the string bounds). Only keywords are removed:
/// property names, types, enums, <c>required</c> and descriptions are kept, and the input is never modified.
/// A schema that refers to itself recursively (<c>$ref</c> cycles) is not rewritten; Anthropic rejects it and the caller must flatten it.
/// </summary>
public static class ProviderSafeSchema
{
    private static readonly string[] AnthropicStripped =
    [
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf",
        "minLength", "maxLength", "maxItems",
        "uniqueItems", "contains", "minContains", "maxContains", "minProperties", "maxProperties", "not"
    ];

    private static readonly string[] GeminiStripped = ["minLength", "maxLength"];

    private static readonly HashSet<string> SchemaMaps = new(StringComparer.Ordinal) { "properties", "$defs", "definitions", "patternProperties" };

    private static readonly HashSet<string> SchemaLists = new(StringComparer.Ordinal) { "anyOf", "allOf", "oneOf", "prefixItems" };

    private static readonly HashSet<string> SchemaValues = new(StringComparer.Ordinal) { "items", "additionalProperties", "not", "if", "then", "else", "contains" };

    /// <summary>The schema without the keywords the provider rejects.</summary>
    public static JsonElement Sanitize(JsonElement schema, ProviderSchemaDialect dialect)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return schema;
        }

        var node = JsonNode.Parse(schema.GetRawText());
        Visit(node, dialect);
        using var document = JsonDocument.Parse(node!.ToJsonString());
        return document.RootElement.Clone();
    }

    private static void Visit(JsonNode? node, ProviderSchemaDialect dialect)
    {
        if (node is not JsonObject schema)
        {
            return;
        }

        var anthropic = dialect == ProviderSchemaDialect.Anthropic;
        foreach (var key in anthropic ? AnthropicStripped : GeminiStripped)
        {
            schema.Remove(key);
        }

        if (anthropic)
        {
            if (schema.TryGetPropertyValue("minItems", out var minItems)
                && (minItems is not JsonValue value || !value.TryGetValue<int>(out var count) || count > 1))
            {
                schema.Remove("minItems");
            }

            if (schema.TryGetPropertyValue("additionalProperties", out var additional)
                && !(additional is JsonValue flag && flag.TryGetValue<bool>(out var open) && !open))
            {
                schema.Remove("additionalProperties");
            }

            // oneOf (exactly one) is not accepted; anyOf (at least one) is the closest accepted form.
            if (schema.Remove("oneOf", out var oneOf) && oneOf is JsonArray && !schema.ContainsKey("anyOf"))
            {
                schema["anyOf"] = oneOf;
            }
        }

        foreach (var (name, child) in schema.ToArray())
        {
            if (SchemaMaps.Contains(name) && child is JsonObject map)
            {
                foreach (var entry in map.ToArray())
                {
                    Visit(entry.Value, dialect);
                }
            }
            else if (SchemaLists.Contains(name) && child is JsonArray list)
            {
                foreach (var entry in list)
                {
                    Visit(entry, dialect);
                }
            }
            else if (SchemaValues.Contains(name))
            {
                Visit(child, dialect);
            }
        }

        // "nullable" is OpenAPI, not JSON Schema, and newer Claude models refuse it: the documented form is a null branch.
        if (anthropic && schema.Remove("nullable", out var nullable)
            && nullable is JsonValue nullableFlag && nullableFlag.TryGetValue<bool>(out var allowsNull) && allowsNull)
        {
            var original = schema.DeepClone();
            schema.Clear();
            schema["anyOf"] = new JsonArray(original, new JsonObject { ["type"] = "null" });
        }
    }
}
