using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>
/// Builds the JSON Schema of a reflection tool's arguments from the CLR types of its parameters, so the model sees nullable
/// numbers, enum names, array item types and nested objects instead of a flat type name.
/// </summary>
internal static class ToolSchemaGenerator
{
    private static readonly JsonSerializerOptions Options = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter() }
    };

    // A parameter type read without nullability context (a string, an array, a record) is not nullable: the schema
    // says "string", not ["string","null"]. Nullable value types such as int? still allow null.
    private static readonly JsonSchemaExporterOptions ExporterOptions = new() { TreatNullObliviousAsNonNullable = true };

    public static string Generate(IReadOnlyList<ReflectionToolParameterDefinition> parameters)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in parameters)
        {
            var node = JsonSchemaExporter.GetJsonSchemaAsNode(Options, parameter.ParameterType, ExporterOptions);
            var property = node as JsonObject ?? new JsonObject();

            // An enum is written as its names, so the schema is a string with the allowed values.
            if (property.ContainsKey("enum") && !property.ContainsKey("type"))
            {
                property["type"] = "string";
            }

            if (!string.IsNullOrWhiteSpace(parameter.Description))
            {
                property["description"] = parameter.Description;
            }

            if (parameter.DefaultValue is not null)
            {
                property["default"] = JsonSerializer.SerializeToNode(parameter.DefaultValue, Options);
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
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        schema["additionalProperties"] = false;
        return schema.ToJsonString();
    }
}
