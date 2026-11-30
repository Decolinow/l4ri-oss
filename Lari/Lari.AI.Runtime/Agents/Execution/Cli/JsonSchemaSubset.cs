using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// A deliberately small JSON Schema validator for structured CLI output. It supports <c>type</c>, <c>enum</c>,
/// <c>const</c>, <c>properties</c>, <c>required</c>, <c>additionalProperties: false</c>, <c>items</c>, numeric bounds
/// and length/size bounds. A schema that uses any other keyword is rejected up front instead of being
/// silently under-enforced.
/// </summary>
public static class JsonSchemaSubset
{
    private static readonly HashSet<string> Supported =
    [
        "$schema", "title", "description", "type", "enum", "const", "properties", "required", "additionalProperties",
        "items", "minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems"
    ];

    /// <summary>Throws <see cref="InvalidOperationException"/> when the text is not a schema this validator can enforce.</summary>
    public static JsonNode ParseSchema(string schemaText)
    {
        JsonNode? schema;
        try { schema = JsonNode.Parse(schemaText); }
        catch (JsonException) { throw new InvalidOperationException("The output schema is not valid JSON."); }
        if (schema is not JsonObject) throw new InvalidOperationException("The output schema must be a JSON object.");
        CheckKeywords(schema, "$");
        return schema;
    }

    private static void CheckKeywords(JsonNode node, string path)
    {
        if (node is not JsonObject obj) throw new InvalidOperationException($"The output schema at {path} must be an object.");
        foreach (var (key, value) in obj)
        {
            if (!Supported.Contains(key))
                throw new InvalidOperationException($"The output schema keyword '{key}' at {path} is not supported.");
            if (key == "properties" && value is JsonObject properties)
                foreach (var (name, child) in properties) CheckKeywords(child!, $"{path}.{name}");
            else if (key == "items" && value is not null) CheckKeywords(value, path + "[]");
            else if (key == "additionalProperties" && value is not null && value.GetValueKind() != JsonValueKind.False)
                throw new InvalidOperationException("Only additionalProperties: false is supported.");
        }
    }

    /// <summary>Returns the first violation as a path-qualified message (never the offending value), or <c>null</c> when valid.</summary>
    public static string? Validate(JsonNode schema, string text)
    {
        JsonNode? value;
        try { value = JsonNode.Parse(text.Trim()); }
        catch (JsonException) { return "The output is not valid JSON."; }
        return Check(schema as JsonObject ?? new JsonObject(), value, "$");
    }

    private static string? Check(JsonObject schema, JsonNode? value, string path)
    {
        if (schema["type"] is { } typeNode)
        {
            var types = typeNode is JsonArray array ? array.Select(t => t?.GetValue<string>()).ToArray() : [typeNode.GetValue<string>()];
            if (!types.Any(type => TypeMatches(type, value))) return $"{path}: expected {string.Join("|", types)}.";
        }
        if (schema["enum"] is JsonArray allowed && !allowed.Any(item => JsonNode.DeepEquals(item, value))) return $"{path}: not one of the allowed values.";
        if (schema.TryGetPropertyValue("const", out var constant) && !JsonNode.DeepEquals(constant, value)) return $"{path}: does not match the required value.";

        switch (value)
        {
            case JsonObject obj:
                if (schema["required"] is JsonArray required)
                    foreach (var name in required.Select(r => r?.GetValue<string>()))
                        if (name is not null && !obj.ContainsKey(name)) return $"{path}: missing required property '{name}'.";
                var properties = schema["properties"] as JsonObject;
                foreach (var (key, child) in obj)
                {
                    if (properties is not null && properties.TryGetPropertyValue(key, out var childSchema))
                    {
                        if (Check(childSchema as JsonObject ?? new JsonObject(), child, $"{path}.{key}") is { } problem) return problem;
                    }
                    else if (schema["additionalProperties"] is { } extra && extra.GetValueKind() == JsonValueKind.False)
                        return $"{path}: unexpected property '{key}'.";
                }
                break;
            case JsonArray items:
                if (schema["minItems"] is { } minItems && items.Count < minItems.GetValue<int>()) return $"{path}: too few items.";
                if (schema["maxItems"] is { } maxItems && items.Count > maxItems.GetValue<int>()) return $"{path}: too many items.";
                if (schema["items"] is JsonObject itemSchema)
                    for (var i = 0; i < items.Count; i++)
                        if (Check(itemSchema, items[i], $"{path}[{i}]") is { } problem) return problem;
                break;
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                if (schema["minLength"] is { } minLength && text.Length < minLength.GetValue<int>()) return $"{path}: too short.";
                if (schema["maxLength"] is { } maxLength && text.Length > maxLength.GetValue<int>()) return $"{path}: too long.";
                break;
            case JsonValue number when number.TryGetValue<double>(out var numeric):
                if (schema["minimum"] is { } min && numeric < min.GetValue<double>()) return $"{path}: below the minimum.";
                if (schema["maximum"] is { } max && numeric > max.GetValue<double>()) return $"{path}: above the maximum.";
                break;
        }
        return null;
    }

    private static bool TypeMatches(string? type, JsonNode? value) => type switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "null" => value is null,
        "number" => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue i && i.GetValueKind() == JsonValueKind.Number && i.TryGetValue<double>(out var d) && d == Math.Floor(d),
        _ => false
    };
}
