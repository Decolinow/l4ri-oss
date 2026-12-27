using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// Decides which tools are sent with <c>strict: true</c>. A strict tool whose schema the API cannot compile makes the whole
/// request fail, so only closed schemas made of known keywords qualify, within the limits of the oldest supported models
/// (platform.claude.com/docs/en/build-with-claude/structured-outputs/schema-rules, checked 2026-12-23).
/// </summary>
internal static class AnthropicToolSchemas
{
    /// <summary>Per-tool option in <see cref="AITool.AdditionalProperties"/>: <c>true</c> asks for strict, <c>false</c> refuses it.</summary>
    internal const string StrictKey = "lari.tool.strict";

    private const int MaxStrictTools = 20;
    private const int MaxOptionalParameters = 24;
    private const int MaxUnionParameters = 16;

    // The bounds are listed because ProviderSafeSchema removes them before sending.
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "$schema", "type", "properties", "required", "additionalProperties", "items", "enum", "const", "anyOf", "description",
        "title", "default", "format", "minItems", "maxItems", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum",
        "multipleOf", "minLength", "maxLength"
    };

    private static readonly HashSet<string> Formats = new(StringComparer.Ordinal)
    {
        "date-time", "time", "date", "duration", "email", "hostname", "uri", "ipv4", "ipv6", "uuid"
    };

    /// <summary>True when the root object of the schema takes no other properties.</summary>
    internal static bool IsClosed(JsonElement schema)
        => schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("additionalProperties", out var open) && open.ValueKind == JsonValueKind.False;

    /// <summary>What the tool asks for: strict, not strict, or <c>null</c> when it says nothing.</summary>
    internal static bool? StrictMark(AIFunction function)
        => function.AdditionalProperties.TryGetValue(StrictKey, out var choice) && choice is bool strict ? strict : null;

    /// <summary>The strict tools of one request, counted against the shared limits.</summary>
    internal sealed class Budget
    {
        private int _tools;
        private int _optional;
        private int _unions;

        public bool Any => _tools > 0;

        /// <summary>The schema to send with <c>strict: true</c>, or null to send the tool as it is.</summary>
        public JsonElement? TryTake(AIFunction function)
        {
            var schema = function.JsonSchema;
            if (_tools >= MaxStrictTools || !IsClosed(schema) || !schema.TryGetProperty("required", out _)) return null;
            int optional = 0, unions = 0;
            if (!Supported(schema, ref optional, ref unions)
                || _optional + optional > MaxOptionalParameters || _unions + unions > MaxUnionParameters) return null;
            _tools++;
            _optional += optional;
            _unions += unions;
            return ProviderSafeSchema.Sanitize(schema, ProviderSchemaDialect.Anthropic);
        }
    }

    private static bool Supported(JsonElement schema, ref int optional, ref int unions)
    {
        if (schema.ValueKind != JsonValueKind.Object) return false;
        var isObject = false;
        foreach (var keyword in schema.EnumerateObject())
        {
            if (!Keywords.Contains(keyword.Name)) return false;
            var value = keyword.Value;
            switch (keyword.Name)
            {
                case "type":
                    if (value.ValueKind == JsonValueKind.Array) unions++;
                    isObject |= value.ValueKind == JsonValueKind.Array
                        ? value.EnumerateArray().Any(item => item.ValueEquals("object"))
                        : value.ValueEquals("object");
                    break;
                case "format":
                    if (value.ValueKind != JsonValueKind.String || !Formats.Contains(value.GetString()!)) return false;
                    break;
                case "enum":
                    if (value.ValueKind != JsonValueKind.Array
                        || value.EnumerateArray().Any(item => item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)) return false;
                    break;
                case "items":
                    if (!Supported(value, ref optional, ref unions)) return false;
                    break;
                case "anyOf":
                    if (value.ValueKind != JsonValueKind.Array || schema.TryGetProperty("type", out _)
                        || schema.TryGetProperty("properties", out _)) return false;
                    unions++;
                    foreach (var branch in value.EnumerateArray())
                        if (!Supported(branch, ref optional, ref unions)) return false;
                    break;
                case "properties":
                    isObject = true;
                    if (value.ValueKind != JsonValueKind.Object) return false;
                    foreach (var property in value.EnumerateObject())
                    {
                        if (!schema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array
                            || !required.EnumerateArray().Any(name => name.ValueEquals(property.Name))) optional++;
                        if (!Supported(property.Value, ref optional, ref unions)) return false;
                    }
                    break;
            }
        }
        return !isObject || IsClosed(schema);
    }
}
