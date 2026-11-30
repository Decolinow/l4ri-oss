using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>A Graph API response whose body was read within a size bound.</summary>
internal sealed record GraphResponse(HttpStatusCode StatusCode, string Body, HttpResponseHeaders? Headers = null)
{
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and <= 299;
}

/// <summary>The request did not complete within its time limit. For a write the remote outcome is unknown.</summary>
internal sealed class GraphTimeoutException(string message) : HttpRequestException(message);

/// <summary>The response body is larger than the bound the client accepts.</summary>
internal sealed class GraphResponseTooLargeException(string message) : HttpRequestException(message);

/// <summary>Strict validation of the Facebook Page id that is placed in a Graph API path.</summary>
internal static partial class GraphPageId
{
    public const string InvalidCode = "invalid_page_id";

    public const string InvalidMessage = "The Facebook Page id must contain only digits.";

    public static bool IsValid(string? pageId) => pageId is not null && Pattern().IsMatch(pageId);

    [GeneratedRegex(@"^[0-9]{1,32}\z")]
    private static partial Regex Pattern();
}

/// <summary>Strict validation of the numeric ids (Instagram account, media container and media ids) placed in a Graph API path.</summary>
internal static partial class GraphNumericId
{
    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);

    [GeneratedRegex(@"^[0-9]{1,32}\z")]
    private static partial Regex Pattern();
}

/// <summary>Sends a Graph API request with its own deadline and reads the response within a bound.</summary>
internal static class GraphHttp
{
    /// <summary>Largest response body the client reads; Graph publish, status and error bodies are far smaller.</summary>
    public const int MaxResponseBytes = 256 * 1024;

    public static async Task<GraphResponse> SendAsync(
        HttpClient httpClient, HttpRequestMessage request, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        try
        {
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            return new GraphResponse(response.StatusCode, body, response.Headers);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GraphTimeoutException("The Facebook request timed out.");
        }
    }

    /// <summary>
    /// True when the failure happened before a connection to the server existed, so a write was certainly not applied.
    /// Any other transport failure leaves the outcome of a write unknown.
    /// </summary>
    public static bool IsDefinitelyNotSent(HttpRequestException exception)
        => exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new GraphResponseTooLargeException("The Facebook response exceeded the size limit.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new GraphResponseTooLargeException("The Facebook response exceeded the size limit.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
