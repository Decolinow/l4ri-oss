using System.Net;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Thrown when the WhatsApp Cloud API returns a non-success response to an
/// outbound call. The raw response body is preserved in <see cref="ResponseBody"/> so retry/outbox logic
/// can key decisions off the Meta error payload; the exception message carries at most the first 500 characters of it.
/// </summary>
public sealed class WhatsAppCloudApiException : Exception
{
    /// <summary>Creates the exception from a failed API response.</summary>
    /// <param name="statusCode">HTTP status of the response.</param>
    /// <param name="responseBody">Raw response body.</param>
    public WhatsAppCloudApiException(HttpStatusCode statusCode, string responseBody)
        : base($"WhatsApp Cloud API returned {statusCode}: {Bounded(responseBody)}")
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    private static string Bounded(string? body)
        => body is { Length: > 500 } ? $"{body[..500]}... [truncated]" : body ?? string.Empty;

    /// <summary>HTTP status code of the failed response.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>Raw response body, as returned by the API.</summary>
    public string ResponseBody { get; }
}
