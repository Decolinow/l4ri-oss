using System.Net;
using System.Text.Json;
using Lari.AI.Providers.Fal.Exceptions;

namespace Lari.AI.Providers.Fal.Http;

/// <summary>Turns a fal error response into a <see cref="FalException"/>.</summary>
internal static class FalErrorMapper
{
    private const int MaxBodyCharacters = 500;

    public static async Task<FalException> MapAsync(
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

        var status = response.StatusCode;
        var category = Categorize(status);
        var detail = ExtractDetail(body);
        var message = $"fal request failed ({(int)status} {category})"
            + (string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}");
        return new FalException(Redact(message, apiKey), category, status, RetryAfter(response));
    }

    public static FalErrorCategory Categorize(HttpStatusCode status) => (int)status switch
    {
        400 or 422 => FalErrorCategory.InvalidRequest,
        401 or 403 => FalErrorCategory.Unauthorized,
        404 => FalErrorCategory.NotFound,
        429 => FalErrorCategory.RateLimited,
        >= 500 => FalErrorCategory.Unavailable,
        _ => FalErrorCategory.Unknown
    };

    public static string Redact(string text, string apiKey)
        => string.IsNullOrEmpty(apiKey) ? text : text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);

    public static string Bounded(string? text)
        => string.IsNullOrWhiteSpace(text) ? string.Empty : text.Length <= MaxBodyCharacters ? text : text[..MaxBodyCharacters];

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

        return Bounded(System.Text.Encoding.UTF8.GetString(buffer, 0, total));
    }

    /// <summary>Extracts <c>detail</c> (a string or a list of <c>msg</c> entries) from an error body.</summary>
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
                    case JsonValueKind.Array:
                        return string.Join("; ", detail.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("msg", out var msg)
                                && msg.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetProperty("msg").GetString()));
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
