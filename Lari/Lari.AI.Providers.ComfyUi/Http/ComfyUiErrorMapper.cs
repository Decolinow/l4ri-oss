using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Http;

/// <summary>
/// Turns a ComfyUI (or proxy) error response into a <see cref="ComfyUiException"/>. The ComfyUI error body schema is
/// inferred, not confirmed, so the reader is defensive: it looks only for the error type and
/// message and for the error types of each node, bounds the text, and never copies prompt or input values.
/// </summary>
internal static class ComfyUiErrorMapper
{
    private const int MaxBodyBytes = 16_384;
    private const int MaxDetailCharacters = 300;

    public static async Task<ComfyUiException> MapAsync(
        HttpResponseMessage response, string token, bool isRead, CancellationToken cancellationToken)
    {
        var body = string.Empty;
        try
        {
            body = await ReadBoundedTextAsync(response.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            // The status code is enough to classify the failure.
        }

        var status = response.StatusCode;
        var category = Categorize(status);
        var detail = ExtractDetail(body, token);
        var message = $"ComfyUI request failed ({(int)status} {category})"
            + (string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}");
        // A server error answering a write may come after the job was accepted; a 4xx or a 429 never does.
        var unknown = !isRead && (int)status >= 500 && status != HttpStatusCode.ServiceUnavailable;
        return new ComfyUiException(Redact(message, token), category, status, unknown);
    }

    public static ComfyUiErrorCategory Categorize(HttpStatusCode status) => (int)status switch
    {
        400 or 413 or 422 => ComfyUiErrorCategory.InvalidWorkflow,
        401 or 403 => ComfyUiErrorCategory.Unauthorized,
        404 => ComfyUiErrorCategory.NotFound,
        408 or 429 or 502 or 503 or 504 => ComfyUiErrorCategory.Unavailable,
        >= 300 and < 400 => ComfyUiErrorCategory.RedirectRefused,
        >= 400 and < 500 => ComfyUiErrorCategory.InvalidWorkflow,
        _ => ComfyUiErrorCategory.Unknown
    };

    private const int MinRedactedPrefix = 8;

    /// <summary>
    /// Removes the token from a message that may echo it, and any prefix of it that is at least 8 characters long (a
    /// cut-off echo of the token is still part of the secret). Redaction runs before any truncation.
    /// </summary>
    public static string Redact(string message, string token)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(message))
        {
            return message;
        }

        message = message.Replace(token, "[redacted]", StringComparison.Ordinal);
        for (var length = Math.Min(token.Length - 1, 512); length >= MinRedactedPrefix; length--)
        {
            message = message.Replace(token[..length], "[redacted]", StringComparison.Ordinal);
        }

        return message;
    }

    private static string ExtractDetail(string body, string token)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    parts.Add(Join(Text(error, "type", token), Text(error, "message", token)));
                }
                else if (error.ValueKind == JsonValueKind.String)
                {
                    parts.Add(Sanitize(error.GetString() ?? string.Empty, MaxDetailCharacters, token));
                }
            }

            if (document.RootElement.TryGetProperty("node_errors", out var nodes) && nodes.ValueKind == JsonValueKind.Object)
            {
                foreach (var node in nodes.EnumerateObject().Take(5))
                {
                    var types = node.Value.ValueKind == JsonValueKind.Object
                        && node.Value.TryGetProperty("errors", out var errors)
                        && errors.ValueKind == JsonValueKind.Array
                            ? string.Join("/", errors.EnumerateArray().Take(3).Select(item => Text(item, "type", token)).Where(t => t.Length > 0))
                            : string.Empty;
                    parts.Add($"node {Sanitize(node.Name, 20, token)}: {(types.Length > 0 ? types : "error")}");
                }
            }

            return Sanitize(string.Join("; ", parts.Where(part => part.Length > 0)), MaxDetailCharacters, token);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string Join(string type, string message)
        => type.Length > 0 && message.Length > 0 ? $"{type} - {message}" : type + message;

    private static string Text(JsonElement element, string name, string token)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? Sanitize(value.GetString() ?? string.Empty, 120, token)
                : string.Empty;

    private static string Sanitize(string value, int max, string token)
    {
        // Redact first: a token that straddles the truncation point must not survive as a fragment.
        value = Redact(value, token);
        var builder = new StringBuilder(Math.Min(value.Length, max));
        foreach (var c in value)
        {
            if (builder.Length >= max)
            {
                break;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString().Trim();
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxBodyBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }
}
