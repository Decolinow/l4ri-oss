using System.Net;
using System.Text.Json;
using Lari.AI.Providers.ElevenLabs.Exceptions;

namespace Lari.AI.Providers.ElevenLabs.Http;

/// <summary>Turns an ElevenLabs error response into an <see cref="ElevenLabsException"/>.</summary>
internal static class ElevenLabsErrorMapper
{
    private const int MaxBodyCharacters = 500;

    public static async Task<ElevenLabsException> MapAsync(
        HttpResponseMessage response, string apiKey, string? subject, CancellationToken cancellationToken)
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

        var status = response.StatusCode;
        var category = Categorize(status);
        var detail = ExtractDetail(body);
        var summary = category == ElevenLabsErrorCategory.NotFound && subject is not null
            ? $"{subject} was not found"
            : detail;
        var message = $"ElevenLabs request failed ({(int)status} {category})"
            + (string.IsNullOrWhiteSpace(summary) ? "." : $": {summary}");
        return new ElevenLabsException(
            Redact(message, apiKey), category, status, RetryAfter(response));
    }

    public static ElevenLabsErrorCategory Categorize(HttpStatusCode status) => (int)status switch
    {
        400 or 422 => ElevenLabsErrorCategory.InvalidRequest,
        401 or 403 => ElevenLabsErrorCategory.Unauthorized,
        404 => ElevenLabsErrorCategory.NotFound,
        409 or 429 => ElevenLabsErrorCategory.RateLimited,
        >= 500 => ElevenLabsErrorCategory.Unavailable,
        _ => ElevenLabsErrorCategory.Unknown
    };

    public static string Redact(string text, string apiKey)
        => string.IsNullOrEmpty(apiKey) ? text : text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);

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
        var buffer = new byte[MaxBodyCharacters * 4];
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

        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
        return text.Length <= MaxBodyCharacters ? text : text[..MaxBodyCharacters];
    }

    /// <summary>Extracts <c>detail[].msg</c>, <c>detail.message</c> or a plain <c>detail</c> string from an error body.</summary>
    private static string ExtractDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("detail", out var detail))
            {
                switch (detail.ValueKind)
                {
                    case JsonValueKind.String:
                        return detail.GetString() ?? string.Empty;
                    case JsonValueKind.Object when detail.TryGetProperty("message", out var message)
                        && message.ValueKind == JsonValueKind.String:
                        return message.GetString() ?? string.Empty;
                    case JsonValueKind.Array:
                        var messages = detail.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("msg", out var msg)
                                && msg.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetProperty("msg").GetString())
                            .ToArray();
                        return string.Join("; ", messages);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall through to the bounded raw text.
        }

        return body;
    }
}
