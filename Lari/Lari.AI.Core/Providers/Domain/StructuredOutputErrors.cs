using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Providers.Domain;

/// <summary>
/// Stable error codes and helpers for structured output (a JSON Schema answer requested through
/// <see cref="ChatOptions.ResponseFormat"/>). The code is the first token of the message, in brackets, and is also
/// stored under <see cref="DataKey"/> in <see cref="Exception.Data"/>.
/// </summary>
public static class StructuredOutputErrors
{
    /// <summary>Key of <see cref="Exception.Data"/> that carries the stable code.</summary>
    public const string DataKey = "lari.error_code";

    /// <summary>The chat client cannot honor the requested response format. Raised before anything is sent.</summary>
    public const string UnsupportedCode = "structured_output_unsupported";

    /// <summary>The final answer of a run did not follow the agent's response schema.</summary>
    public const string InvalidCode = "structured_output_invalid";

    /// <summary>Chat option key that tells a provider whether the agent asked for strict schema enforcement.</summary>
    public const string StrictOptionKey = "lari.structured_output.strict";

    /// <summary>
    /// The error a chat client raises, before sending, when it cannot honor a response format. Not retryable, and
    /// names the provider.
    /// </summary>
    public static LariException Unsupported(string provider, string detail)
    {
        var error = new LariException(
            LariErrorCategory.InvalidRequest,
            $"[{UnsupportedCode}] Provider '{provider}' cannot honor the requested response format: {detail}");
        error.Data[DataKey] = UnsupportedCode;
        error.Data["lari.provider"] = provider;
        return error;
    }

    /// <summary>
    /// Reads the response format of <paramref name="options"/>. Returns false when the request asks for plain text
    /// (no format, or <see cref="ChatResponseFormat.Text"/>), so a caller that gets false changes nothing in its request.
    /// </summary>
    public static bool TryGetRequest(ChatOptions? options, out StructuredOutputRequest request)
    {
        if (options?.ResponseFormat is ChatResponseFormatJson json)
        {
            var strict = true;
            if (options.AdditionalProperties is not null
                && options.AdditionalProperties.TryGetValue(StrictOptionKey, out var flag)
                && flag is bool value)
            {
                strict = value;
            }

            request = new StructuredOutputRequest(
                json.Schema,
                string.IsNullOrWhiteSpace(json.SchemaName) ? "response" : json.SchemaName!,
                json.SchemaDescription,
                strict);
            return true;
        }

        request = default!;
        return false;
    }
}

/// <summary>A response format request read from <see cref="ChatOptions"/>. <see cref="Schema"/> is null for plain JSON.</summary>
public sealed record StructuredOutputRequest(
    JsonElement? Schema,
    string SchemaName,
    string? SchemaDescription,
    bool Strict);
