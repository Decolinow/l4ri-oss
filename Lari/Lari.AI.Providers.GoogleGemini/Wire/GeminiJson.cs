using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.GoogleGemini.Exceptions;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>
/// Defensive JSON reads over answers whose exact schema is not fully confirmed: every field is looked up under its
/// snake_case and camelCase spelling, a missing or differently typed field reads as absent, and unknown fields are ignored.
/// </summary>
internal static class GeminiJson
{
    public static JsonDocument Parse(byte[] body)
    {
        try
        {
            var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw Invalid("The Gemini answer is not a JSON object.");
            }

            return document;
        }
        catch (JsonException exception)
        {
            throw new GeminiException(
                GeminiErrorCategory.InvalidResponse,
                "The Gemini answer is not valid JSON; the call may still have been processed and billed.",
                isOutcomeUnknown: true,
                innerException: exception);
        }
    }

    /// <summary>Returns the first property present under any of <paramref name="names"/>, or null.</summary>
    public static JsonElement? Prop(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return value;
            }
        }

        return null;
    }

    public static string? Str(JsonElement element, params string[] names)
        => Prop(element, names) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static IEnumerable<JsonElement> Items(JsonElement element, params string[] names)
        => Prop(element, names) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    public static long? Long(JsonElement element, params string[] names)
    {
        if (Prop(element, names) is not { } value)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) && number >= 0 => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    /// <summary>Maps a token usage object, as the Interactions API and <c>generateContent</c> spell it, to <see cref="GenerationUsage"/>.</summary>
    public static GenerationUsage? Usage(JsonElement root)
    {
        if (Prop(root, "usage", "usage_metadata", "usageMetadata") is not { ValueKind: JsonValueKind.Object } usage)
        {
            return null;
        }

        var result = new GenerationUsage(
            InputTokens: Long(usage, "total_input_tokens", "input_tokens", "prompt_token_count", "promptTokenCount", "inputTokens"),
            OutputTokens: Long(usage, "total_output_tokens", "output_tokens", "candidates_token_count", "candidatesTokenCount", "outputTokens"),
            TotalTokens: Long(usage, "total_tokens", "total_token_count", "totalTokenCount", "totalTokens"),
            ThinkingTokens: Long(usage, "total_thought_tokens", "thought_tokens", "thoughts_token_count", "thoughtsTokenCount", "thoughtTokens"));
        return result.IsEmpty ? null : result;
    }

    public static GeminiException Invalid(string message)
        => new(GeminiErrorCategory.InvalidResponse, message);
}
