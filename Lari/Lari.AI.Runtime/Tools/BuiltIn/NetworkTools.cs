using System.Net;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Text;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Basic network tools for AI agents to interact with web services.
/// </summary>
public class NetworkTools(HttpClient httpClient, ILogger<NetworkTools>? logger = null)
{
    /// <summary>
    /// Upper bound on the bytes read from a fetched body. Larger bodies are
    /// truncated so a remote endpoint cannot force unbounded memory use.
    /// </summary>
    public const int MaxResponseBytes = 1024 * 1024;

    private const string TruncationMarker = "\n[Content truncated: the response exceeded the size limit.]";
    private const int MaxRedirects = 5;
    private const string GenericNetworkError = "Network error: the URL could not be fetched.";
    private const string GenericError = "Error: the URL could not be fetched.";

    private readonly HttpClient _httpClient = httpClient;
    private readonly ILogger<NetworkTools>? _logger = logger;

    /// <summary>The <c>fetch_url_content</c> tool: fetches the text of an http or https address.</summary>
    [Description("Fetches the text content of a URL (HTML, JSON, or plain text).")]
    [LariTool("fetch_url_content", Annotation = "Fetching ${url}", Risk = ToolRisk.ReadOnly)]
    public async Task<string> FetchUrlContentAsync(
        [Description("The absolute URL to fetch content from (http/https).")] string url,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            throw new ToolExecutionException(ToolErrorCodes.InvalidArguments, "Error: Invalid URL. Only http and https protocols are supported.");
        }

        try
        {
            // Headers only: the body is read below, in bounded chunks, so a large response is never buffered whole.
            // Redirects are followed by hand, a few hops at most, because the shared handler must not follow them itself:
            // every hop goes through the same client, so the connect callback of OutboundHttpPolicy validates the address of
            // each one.
            var current = uri;
            var response = await _httpClient.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            for (var hop = 0; IsRedirect(response.StatusCode); hop++)
            {
                var next = response.Headers.Location is { } location
                    ? (location.IsAbsoluteUri ? location : new Uri(current, location))
                    : null;
                response.Dispose();
                if (hop >= MaxRedirects
                    || next is null
                    || (next.Scheme != "http" && next.Scheme != "https")
                    || (current.Scheme == "https" && next.Scheme == "http"))
                {
                    _logger?.LogWarning(
                        "fetch_url_content refused a redirect from {Scheme}://{Host}.", current.Scheme, current.Host);
                    throw new ToolExecutionException(ToolErrorCodes.ToolError, GenericNetworkError);
                }

                current = next;
                response = await _httpClient.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }

            using var finalResponse = response;
            if (!finalResponse.IsSuccessStatusCode)
            {
                // Status and body are logged, not returned, so the model only sees a generic failure.
                _logger?.LogWarning(
                    "fetch_url_content received HTTP {StatusCode} from {Scheme}://{Host}.",
                    (int)finalResponse.StatusCode,
                    current.Scheme,
                    current.Host);
                throw new ToolExecutionException(ToolErrorCodes.ToolError, GenericNetworkError);
            }

            return await ReadBoundedTextAsync(finalResponse.Content, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled run is not a fetch error. An HttpClient timeout still falls through to the generic error.
            throw;
        }
        catch (ToolExecutionException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "fetch_url_content request to {Scheme}://{Host} failed.", uri.Scheme, uri.Host);
            throw new ToolExecutionException(ToolErrorCodes.ToolError, GenericNetworkError);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "fetch_url_content failed for {Scheme}://{Host}.", uri.Scheme, uri.Host);
            throw new ToolExecutionException(ToolErrorCodes.ToolError, GenericError);
        }
    }

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8_192];
        var truncated = false;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            var remaining = MaxResponseBytes - (int)buffer.Length;
            if (read > remaining)
            {
                buffer.Write(chunk, 0, remaining);
                truncated = true;
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        var text = ResolveEncoding(content.Headers.ContentType?.CharSet)
            .GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return truncated ? text + TruncationMarker : text;
    }

    private static Encoding ResolveEncoding(string? charSet)
    {
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charSet);
        }
        catch (ArgumentException)
        {
            // Unsupported charset from the remote endpoint: fall back to UTF-8.
            return Encoding.UTF8;
        }
    }
}
