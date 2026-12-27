using Lari.AI.Core.Tools.Domain;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>
/// Builds a JSON Schema from the flat parameter list of a descriptor. It is the one builder for descriptors that carry no
/// <see cref="ToolDescriptor.InputSchemaJson"/>: API tools, the delegation tool of the CLI bridge, and descriptors saved on
/// an agent. Reflection tools get a richer schema from <see cref="ToolSchemaGenerator"/>.
/// </summary>
internal static class ToolSchemaFromParameters
{
    /// <param name="parameters">The flat parameters.</param>
    /// <param name="closed">
    /// <c>true</c> (what a model is shown) says no other argument is allowed; <c>false</c> leaves the object open, which is
    /// what validation of a descriptor without a schema uses so a call with an extra argument keeps working.
    /// </param>
    public static string Build(IReadOnlyList<ToolParameterDescriptor> parameters, bool closed = true)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in parameters)
        {
            var jsonType = NormalizeType(parameter.TypeName);
            var property = new JsonObject
            {
                ["type"] = jsonType
            };
            if (jsonType == "array")
            {
                property["items"] = new JsonObject
                {
                    ["type"] = InferArrayItemType(parameter.TypeName)
                };
            }

            if (!string.IsNullOrWhiteSpace(parameter.Description))
            {
                property["description"] = parameter.Description;
            }

            if (parameter.DefaultValue is not null)
            {
                property["default"] = parameter.DefaultValue is string text
                    ? ParseDefault(parameter.TypeName, text)
                    : JsonSerializer.SerializeToNode(parameter.DefaultValue);
            }

            properties[parameter.Name] = property;
            if (parameter.IsRequired)
            {
                required.Add(parameter.Name);
            }
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (closed)
        {
            schema["additionalProperties"] = false;
        }

        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return schema.ToJsonString();
    }

    private static string NormalizeType(string typeName)
    {
        var normalized = typeName.Trim().ToLowerInvariant();
        if (normalized is "integer" or "int" or "long" or "int32" or "int64")
        {
            return "integer";
        }

        if (normalized is "number" or "float" or "double" or "decimal")
        {
            return "number";
        }

        if (normalized is "boolean" or "bool")
        {
            return "boolean";
        }

        // Reflection descriptors historically exposed Type.Name (for example
        // IReadOnlyDictionary`2 and IReadOnlyList`1) rather than a JSON type.
        // Keep the descriptor contract small, but preserve the object/array
        // shape so models can produce callable arguments for structured tools.
        if (normalized == "object" || normalized.Contains("dictionary", StringComparison.Ordinal))
        {
            return "object";
        }

        if (normalized == "array"
            || normalized.EndsWith("[]", StringComparison.Ordinal)
            || normalized.Contains("list", StringComparison.Ordinal)
            || normalized.Contains("collection", StringComparison.Ordinal)
            || normalized.Contains("enumerable", StringComparison.Ordinal))
        {
            return "array";
        }

        return "string";
    }

    private static string InferArrayItemType(string typeName)
    {
        var normalized = typeName.Trim().ToLowerInvariant();
        if (normalized.EndsWith("[]", StringComparison.Ordinal))
        {
            return NormalizeType(normalized[..^2]);
        }

        return "string";
    }

    private static JsonNode? ParseDefault(string typeName, string value)
        => NormalizeType(typeName) switch
        {
            "integer" when long.TryParse(value, out var integer)
                => JsonValue.Create(integer),
            "number" when decimal.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var number)
                => JsonValue.Create(number),
            "boolean" when bool.TryParse(value, out var boolean)
                => JsonValue.Create(boolean),
            "object" or "array" => JsonNode.Parse(value),
            _ => JsonValue.Create(value)
        };
}
