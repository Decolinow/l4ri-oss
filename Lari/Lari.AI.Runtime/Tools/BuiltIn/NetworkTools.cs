using System.Net;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Security;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Text;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Basic network tools for AI agents to interact with web services.
/// </summary>
public class NetworkTools(OutboundHttpClients clients, ILogger<NetworkTools>? logger = null)
{
    /// <summary>
    /// Upper bound on the bytes read from a fetched body. Larger bodies are
    /// truncated so a remote endpoint cannot force unbounded memory use.
    /// </summary>
    public const int MaxResponseBytes = 1024 * 1024;

    private const string TruncationMarker = "\n[Content truncated: the response was larger than the 1 MiB this tool reads, so only the first 1 MiB is shown.]";
    private const int MaxRedirects = 5;
    private const string GenericNetworkError = "Network error: the URL could not be fetched.";
    private const string GenericError = "Error: the URL could not be fetched.";

    private readonly HttpClient _httpClient = clients.ModelSupplied;
    private readonly ILogger<NetworkTools>? _logger = logger;

    /// <summary>The <c>fetch_url_content</c> tool: fetches the text of an http or https address.</summary>
    [Description("Fetches the content of a URL (HTML, JSON, or plain text). An HTML page is returned as its readable text (title, body and links) without scripts or markup; set raw to true to get the HTML source instead.")]
    [LariTool("fetch_url_content", Annotation = "Fetching ${url}", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public async Task<string> FetchUrlContentAsync(
        [Description("The absolute URL to fetch content from (http/https).")] string url,
        [Description("Set to true to get the raw HTML source of a page instead of its readable text. Defaults to false.")] bool raw = false,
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

            if (finalResponse.Content.Headers.ContentType?.MediaType is { } mediaType && !IsTextual(mediaType))
            {
                // A PDF, an image or an archive decoded as UTF-8 is unreadable text: say what arrived instead.
                throw new ToolExecutionException(
                    ToolErrorCodes.ToolError,
                    $"Error: the URL returned {SafeMediaType(mediaType)}, which is not text. This tool reads HTML, plain text, JSON and XML.");
            }

            var text = await ReadBoundedTextAsync(finalResponse.Content, cancellationToken);
            return !raw && HtmlTextExtractor.LooksLikeHtml(finalResponse.Content.Headers.ContentType?.MediaType, text)
                ? HtmlTextExtractor.Extract(text)
                : text;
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

    private static bool IsTextual(string mediaType)
    {
        var type = mediaType.Trim().ToLowerInvariant();
        return type.StartsWith("text/", StringComparison.Ordinal)
            || type.EndsWith("+json", StringComparison.Ordinal)
            || type.EndsWith("+xml", StringComparison.Ordinal)
            || type is "application/json" or "application/xml" or "application/xhtml+xml" or "application/javascript"
                or "application/x-javascript" or "application/ecmascript" or "application/x-ndjson" or "application/yaml"
                or "application/x-yaml" or "application/x-www-form-urlencoded" or "application/octet-stream";
    }

    // The type comes from the remote server: keep only a short token of safe characters in the message.
    private static string SafeMediaType(string mediaType)
    {
        var safe = new string(mediaType.Where(character => char.IsAsciiLetterOrDigit(character) || character is '/' or '+' or '.' or '-').Take(60).ToArray());
        return safe.Length == 0 ? "a binary type" : safe;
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

        var encoding = ResolveEncoding(content.Headers.ContentType?.CharSet);
        if (encoding is UTF8Encoding && buffer.GetBuffer().AsSpan(0, (int)Math.Min(buffer.Length, 4_096)).Contains((byte)0))
        {
            // A NUL byte never occurs in text: the body is binary whatever its declared type says (for example a zip served as octet-stream).
            throw new ToolExecutionException(
                ToolErrorCodes.ToolError,
                "Error: the URL returned binary content, which is not text. This tool reads HTML, plain text, JSON and XML.");
        }

        var text = encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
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
