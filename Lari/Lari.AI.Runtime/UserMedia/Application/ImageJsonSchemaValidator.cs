using System.Text.Json;

namespace Lari.AI.Runtime.UserMedia.Application;

/// <summary>
/// Checks a JSON value against the part of JSON Schema that structured vision answers use: <c>type</c> (one name or a list),
/// <c>enum</c>, <c>const</c>, <c>required</c>, <c>properties</c>, <c>additionalProperties</c>, <c>items</c>, <c>minItems</c>,
/// <c>maxItems</c>, <c>minimum</c>, <c>maximum</c>, <c>minLength</c> and <c>maxLength</c>. Any other keyword is ignored, so a richer
/// schema still guides the model and is only checked as far as this subset goes.
/// </summary>
public static class ImageJsonSchemaValidator
{
    private const int MaxDepth = 16;

    /// <summary>Returns <c>null</c> when <paramref name="value"/> matches <paramref name="schema"/>, otherwise a short description of the first mismatch.</summary>
    public static string? Validate(JsonElement schema, JsonElement value) => Check(schema, value, "$", 0);

    private static string? Check(JsonElement schema, JsonElement value, string path, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > MaxDepth)
        {
            return null;
        }

        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type, value))
        {
            return $"{path}: expected {Describe(type)}";
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && !allowed.EnumerateArray().Any(candidate => Same(candidate, value)))
        {
            return $"{path}: not one of the allowed values";
        }

        if (schema.TryGetProperty("const", out var constant) && !Same(constant, value))
        {
            return $"{path}: must be the constant value";
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (schema.TryGetProperty("minimum", out var min) && min.TryGetDouble(out var lower) && value.GetDouble() < lower)
                {
                    return $"{path}: below the minimum {lower}";
                }

                if (schema.TryGetProperty("maximum", out var max) && max.TryGetDouble(out var upper) && value.GetDouble() > upper)
                {
                    return $"{path}: above the maximum {upper}";
                }

                break;
            case JsonValueKind.String:
                var length = value.GetString()!.Length;
                if (schema.TryGetProperty("minLength", out var minLength) && minLength.TryGetInt32(out var shortest) && length < shortest)
                {
                    return $"{path}: shorter than {shortest} characters";
                }

                if (schema.TryGetProperty("maxLength", out var maxLength) && maxLength.TryGetInt32(out var longest) && length > longest)
                {
                    return $"{path}: longer than {longest} characters";
                }

                break;
            case JsonValueKind.Array:
                var count = value.GetArrayLength();
                if (schema.TryGetProperty("minItems", out var minItems) && minItems.TryGetInt32(out var fewest) && count < fewest)
                {
                    return $"{path}: fewer than {fewest} items";
                }

                if (schema.TryGetProperty("maxItems", out var maxItems) && maxItems.TryGetInt32(out var most) && count > most)
                {
                    return $"{path}: more than {most} items";
                }

                if (schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
                {
                    var index = 0;
                    foreach (var element in value.EnumerateArray())
                    {
                        if (Check(items, element, $"{path}[{index++}]", depth + 1) is { } error)
                        {
                            return error;
                        }
                    }
                }

                break;
            case JsonValueKind.Object:
                if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
                {
                    foreach (var name in required.EnumerateArray())
                    {
                        if (name.ValueKind == JsonValueKind.String && !value.TryGetProperty(name.GetString()!, out _))
                        {
                            return $"{path}: missing required property \"{name.GetString()}\"";
                        }
                    }
                }

                var properties = schema.TryGetProperty("properties", out var declared) && declared.ValueKind == JsonValueKind.Object
                    ? declared
                    : (JsonElement?)null;
                schema.TryGetProperty("additionalProperties", out var additional);
                foreach (var property in value.EnumerateObject())
                {
                    if (properties is { } known && known.TryGetProperty(property.Name, out var propertySchema))
                    {
                        if (Check(propertySchema, property.Value, $"{path}.{property.Name}", depth + 1) is { } error)
                        {
                            return error;
                        }
                    }
                    else if (additional.ValueKind == JsonValueKind.False)
                    {
                        return $"{path}: unexpected property \"{property.Name}\"";
                    }
                    else if (additional.ValueKind == JsonValueKind.Object
                        && Check(additional, property.Value, $"{path}.{property.Name}", depth + 1) is { } extra)
                    {
                        return extra;
                    }
                }

                break;
        }

        return null;
    }

    private static bool TypeMatches(JsonElement type, JsonElement value)
    {
        if (type.ValueKind == JsonValueKind.Array)
        {
            return type.EnumerateArray().Any(candidate => TypeMatches(candidate, value));
        }

        return type.ValueKind != JsonValueKind.String || type.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number
                && (value.TryGetInt64(out _) || Math.Abs(value.GetDouble() % 1) < double.Epsilon),
            _ => true
        };
    }

    private static string Describe(JsonElement type)
        => type.ValueKind == JsonValueKind.Array ? string.Join(" or ", type.EnumerateArray().Select(t => t.ToString())) : type.ToString();

    private static bool Same(JsonElement left, JsonElement right)
        => left.ValueKind == right.ValueKind && left.GetRawText() == right.GetRawText()
            || left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number && left.GetDouble() == right.GetDouble();
}
