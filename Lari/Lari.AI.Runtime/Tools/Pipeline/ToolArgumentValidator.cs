using System.Text.Json;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// Checks call arguments against the JSON Schema the model was given. It understands only <c>type</c>, <c>required</c>,
/// <c>properties</c>, <c>items</c>, <c>enum</c> and a boolean <c>additionalProperties</c>; every other keyword
/// (<c>format</c>, <c>pattern</c>, <c>oneOf</c>, <c>$ref</c>, and so on) is ignored. When in doubt a value is accepted,
/// because a validator that is stricter than the tool would block working tools.
/// </summary>
internal static class ToolArgumentValidator
{
    private const int MaxDepth = 32;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    /// <summary>The problems found, empty when the arguments are acceptable.</summary>
    public static IReadOnlyList<string> Validate(string schemaJson, string argumentsJson)
    {
        JsonDocument schemaDocument;
        try
        {
            schemaDocument = JsonDocument.Parse(schemaJson);
        }
        catch (JsonException)
        {
            return [];
        }

        using (schemaDocument)
        {
            JsonDocument argumentsDocument;
            try
            {
                argumentsDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            }
            catch (JsonException)
            {
                // Malformed text is reported by whoever parses it to run the tool.
                return [];
            }

            using (argumentsDocument)
            {
                var arguments = argumentsDocument.RootElement;
                if (arguments.ValueKind == JsonValueKind.Null)
                {
                    arguments = EmptyObject;
                }

                if (arguments.ValueKind != JsonValueKind.Object)
                {
                    return ["arguments must be a JSON object"];
                }

                var messages = new List<string>();
                Check(schemaDocument.RootElement, arguments, string.Empty, messages, depth: 0);
                return messages;
            }
        }
    }

    private static void Check(JsonElement schema, JsonElement value, string path, List<string> messages, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > MaxDepth)
        {
            return;
        }

        // A null is treated as "not supplied": the tools themselves take null for an optional value.
        if (value.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (schema.TryGetProperty("type", out var typeKeyword) && !MatchesType(typeKeyword, value, out var expected))
        {
            messages.Add($"{Label(path)}expected {expected} but received {Describe(value)}");
            return;
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && !allowed.EnumerateArray().Any(candidate => SameValue(candidate, value)))
        {
            messages.Add(
                $"{Label(path)}expected one of {string.Join(", ", allowed.EnumerateArray().Select(Display))} but received {value.GetRawText()}");
            return;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            CheckObject(schema, value, path, messages, depth);
        }
        else if (value.ValueKind == JsonValueKind.Array
            && schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            var index = 0;
            foreach (var element in value.EnumerateArray())
            {
                Check(items, element, $"{path}[{index}]", messages, depth + 1);
                index++;
            }
        }
    }

    private static void CheckObject(JsonElement schema, JsonElement value, string path, List<string> messages, int depth)
    {
        var supplied = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
        {
            supplied[property.Name] = property.Value;
        }

        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            var missing = required.EnumerateArray()
                .Where(name => name.ValueKind == JsonValueKind.String && !supplied.ContainsKey(name.GetString()!))
                .Select(name => name.GetString()!)
                .ToArray();
            if (missing.Length > 0)
            {
                if (path.Length == 0)
                {
                    messages.Add($"missing required parameter(s) {string.Join(", ", missing)}");
                }
                else
                {
                    messages.AddRange(missing.Select(name => $"{path}.{name}: required property is missing"));
                }
            }
        }

        var declared = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                declared[property.Name] = property.Value;
            }
        }

        foreach (var (name, propertyValue) in supplied)
        {
            if (declared.TryGetValue(name, out var propertySchema))
            {
                Check(propertySchema, propertyValue, path.Length == 0 ? name : $"{path}.{name}", messages, depth + 1);
            }
            else if (schema.TryGetProperty("additionalProperties", out var additional)
                && additional.ValueKind == JsonValueKind.False)
            {
                messages.Add($"{(path.Length == 0 ? name : $"{path}.{name}")}: unexpected property");
            }
        }
    }

    private static bool MatchesType(JsonElement typeKeyword, JsonElement value, out string expected)
    {
        var names = typeKeyword.ValueKind switch
        {
            JsonValueKind.String => [typeKeyword.GetString()!],
            JsonValueKind.Array => typeKeyword.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToArray(),
            _ => []
        };
        expected = string.Join(" or ", names);

        // An unreadable "type" keyword is not a reason to refuse a call.
        return names.Length == 0 || names.Any(name => IsOfType(name, value));
    }

    private static bool IsOfType(string name, JsonElement value)
        => name switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "integer" => value.ValueKind == JsonValueKind.Number && IsIntegral(value),
            "number" => value.ValueKind == JsonValueKind.Number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true
        };

    private static bool IsIntegral(JsonElement number)
        => number.TryGetInt64(out _)
            || (number.TryGetDecimal(out var decimalValue) && decimalValue == decimal.Truncate(decimalValue));

    private static bool SameValue(JsonElement allowed, JsonElement value)
        => allowed.ValueKind == JsonValueKind.String && value.ValueKind == JsonValueKind.String
            ? string.Equals(allowed.GetString(), value.GetString(), StringComparison.OrdinalIgnoreCase)
            : allowed.ValueKind == value.ValueKind && allowed.GetRawText() == value.GetRawText();

    private static string Display(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();

    private static string Describe(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            _ => value.ValueKind.ToString().ToLowerInvariant()
        };

    private static string Label(string path) => path.Length == 0 ? string.Empty : path + ": ";
}
