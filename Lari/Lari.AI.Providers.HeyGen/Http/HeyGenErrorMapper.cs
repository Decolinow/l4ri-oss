using System.Net;
using System.Text.Json;
using Lari.AI.Providers.HeyGen.Exceptions;

namespace Lari.AI.Providers.HeyGen.Http;

/// <summary>Turns a HeyGen error response into a <see cref="HeyGenException"/>.</summary>
internal static class HeyGenErrorMapper
{
    private const int MaxBodyCharacters = 500;

    public static async Task<HeyGenException> MapAsync(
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

        var (code, detail) = Extract(body);
        var status = response.StatusCode;
        var category = Categorize(status, code);
        var message = $"HeyGen request failed ({(int)status} {category}"
            + (code is null ? ")" : $", {code})")
            + (string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}");
        return new HeyGenException(Redact(message, apiKey), category, status, code, RetryAfter(response));
    }

    public static HeyGenErrorCategory Categorize(HttpStatusCode status, string? code) => (int)status switch
    {
        400 or 422 => HeyGenErrorCategory.InvalidRequest,
        401 or 403 => HeyGenErrorCategory.Unauthorized,
        404 => HeyGenErrorCategory.NotFound,
        409 => code is "resource_not_ready" or "request_in_progress" or "voice_not_ready"
            ? HeyGenErrorCategory.NotReady
            : HeyGenErrorCategory.Conflict,
        429 => code == "quota_exceeded" ? HeyGenErrorCategory.QuotaExceeded : HeyGenErrorCategory.RateLimited,
        >= 500 => HeyGenErrorCategory.Unavailable,
        _ => HeyGenErrorCategory.Unknown
    };

    public static string Redact(string text, string apiKey)
        => string.IsNullOrEmpty(apiKey) ? text : text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);

    public static string? Bounded(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Length <= MaxBodyCharacters ? text : text[..MaxBodyCharacters];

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

        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    // Reads error.code and error.message; a body that is not that shape is returned as bounded text.
    private static (string? Code, string? Detail) Extract(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (Bounded(code), Bounded(message));
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall through to the bounded raw text.
        }

        return (null, Bounded(body));
    }
}
