using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.GoogleGemini.Exceptions;

namespace Lari.AI.Providers.GoogleGemini.Http;

/// <summary>Turns an error answer of the Gemini API into a <see cref="GeminiException"/> and keeps the key out of every message.</summary>
internal static class GeminiErrorMapper
{
    public const int MaxMessageCharacters = 500;
    private const int MaxErrorBodyBytes = 16 * 1024;

    public static async Task<GeminiException> MapAsync(
        HttpResponseMessage response, string apiKey, CancellationToken cancellationToken)
    {
        var body = string.Empty;
        try
        {
            body = await ReadBoundedAsync(response.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            // The status code is enough to classify the failure.
        }

        var (status, detail) = Parse(body);
        var category = Categorize(response.StatusCode, status, detail);
        var message = $"Gemini request failed ({(int)response.StatusCode} {Code(category)})"
            + (string.IsNullOrWhiteSpace(detail) ? "." : $": {Bounded(detail)}");
        return new GeminiException(
            category, Redact(message, apiKey), response.StatusCode, RetryAfter(response));
    }

    public static GeminiErrorCategory Categorize(HttpStatusCode httpStatus, string? errorStatus, string? message)
    {
        var code = (int)httpStatus;
        if (code == 429)
        {
            return GeminiErrorCategory.QuotaRejected;
        }

        if (code >= 500)
        {
            return GeminiErrorCategory.Unavailable;
        }

        if (code is 401 or 403)
        {
            return GeminiErrorCategory.Unauthorized;
        }

        if (code == 404)
        {
            return GeminiErrorCategory.NotFound;
        }

        if (code is 400 or 422 or 413)
        {
            if (message?.Contains("API key", StringComparison.OrdinalIgnoreCase) == true)
            {
                return GeminiErrorCategory.Unauthorized;
            }

            return GeminiSafety.MentionsSafety(errorStatus) || GeminiSafety.MentionsSafety(message)
                ? GeminiErrorCategory.SafetyBlocked
                : GeminiErrorCategory.InvalidRequest;
        }

        return GeminiErrorCategory.GenerationFailed;
    }

    public static string Redact(string text, string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(text))
        {
            return text;
        }

        var redacted = text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        if (apiKey.Length >= 12)
        {
            redacted = redacted.Replace(apiKey[..8], "[redacted]", StringComparison.Ordinal);
        }

        return redacted;
    }

    public static string Bounded(string? text)
        => string.IsNullOrWhiteSpace(text) ? string.Empty : text.Length <= MaxMessageCharacters ? text : text[..MaxMessageCharacters];

    private static string Code(GeminiErrorCategory category) => category switch
    {
        GeminiErrorCategory.QuotaRejected => GeminiErrorCodes.QuotaRejected,
        GeminiErrorCategory.Unavailable => GeminiErrorCodes.Unavailable,
        GeminiErrorCategory.Unauthorized => GeminiErrorCodes.Unauthorized,
        GeminiErrorCategory.NotFound => GeminiErrorCodes.NotFound,
        GeminiErrorCategory.SafetyBlocked => GeminiErrorCodes.SafetyBlocked,
        GeminiErrorCategory.InvalidRequest => GeminiErrorCodes.InvalidRequest,
        _ => GeminiErrorCodes.GenerationFailed
    };

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxErrorBodyBytes];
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

    /// <summary>Extracts <c>error.status</c> and <c>error.message</c> of a Google-style error body; falls back to the bounded raw text.</summary>
    private static (string? Status, string Detail) Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, string.Empty);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                var status = error.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (status, message ?? status ?? string.Empty);
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall through to the bounded raw text.
        }

        return (null, Bounded(body));
    }
}
