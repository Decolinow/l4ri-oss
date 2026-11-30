using System.Text.Encodings.Web;
using System.Text.Json;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// The JSON for every memory text a model reads (the recalled-memory block, the <c>save_memory</c> and <c>search_memory</c>
/// results). The relaxed encoder keeps accented letters as they are, so Portuguese text stays legible and is not inflated into
/// a numeric escape per letter; quotes, backslashes and control characters are still escaped. The angle brackets are escaped after
/// serialising (as the JSON escapes for U+003C and U+003E), so a memory that contains a closing tag can still not forge the end of the
/// block that wraps it. The result stays valid JSON.
/// </summary>
public static class ModelFacingJson
{
    /// <summary>Options with the relaxed encoder and default (PascalCase) names, for the recalled-memory block.</summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Options with camelCase names and the relaxed encoder, for tool results.</summary>
    public static JsonSerializerOptions CamelCaseOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Serializes <paramref name="value"/> with <paramref name="options"/> (default <see cref="Options"/>) and escapes the angle brackets of the result.</summary>
    public static string Serialize<T>(T value, JsonSerializerOptions? options = null)
        => EscapeAngleBrackets(JsonSerializer.Serialize(value, options ?? Options));

    /// <summary>Angle brackets only occur inside JSON strings, so replacing them by their escapes never changes the structure.</summary>
    public static string EscapeAngleBrackets(string json)
        => json.Contains('<') || json.Contains('>')
            ? json.Replace("<", "\\u003C", StringComparison.Ordinal).Replace(">", "\\u003E", StringComparison.Ordinal)
            : json;
}
