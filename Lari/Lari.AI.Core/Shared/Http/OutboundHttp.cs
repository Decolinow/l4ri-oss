using Lari.AI.Core.Generation.Download;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Shared.Http;

/// <summary>An outbound API response whose body was read within a size bound.</summary>
public sealed record OutboundHttpResponse(HttpStatusCode StatusCode, string Body, HttpResponseHeaders Headers)
{
    /// <summary>True for a 2xx status code.</summary>
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and <= 299;
}

/// <summary>The request did not complete within its time limit. For a write the remote outcome is unknown.</summary>
public sealed class OutboundHttpTimeoutException(string message) : HttpRequestException(message);

/// <summary>The response body is larger than the bound the client accepts.</summary>
public sealed class OutboundHttpResponseTooLargeException(string message) : HttpRequestException(message);

/// <summary>
/// Shared HTTP behaviour of the outbound API clients: one deadline per call (linked to the caller's token), a
/// bounded response read, a primary handler that never follows redirects, and failure text that never carries a
/// credential.
/// </summary>
public static partial class OutboundHttp
{
    /// <summary>Largest response body an outbound client reads; publish, status and error bodies are far smaller.</summary>
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>Longest failure text a client returns.</summary>
    public const int MaxFailureTextLength = 1_000;

    /// <summary>
    /// A primary handler for an outbound client. It never follows a redirect, so an access token or a request body is
    /// never replayed against a host the provider named in a response.
    /// </summary>
    public static HttpMessageHandler CreateNoRedirectHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };

    /// <summary>
    /// The handler of <see cref="CreateNoRedirectHandler"/> for a client that also connects to an address a provider names
    /// in a response (an upload or media URL): every connection outside the operator's <paramref name="configuredBase"/> is
    /// refused when it resolves to a private, link-local or metadata address. An ambient proxy of the host is still used;
    /// the destination rule then belongs to the proxy.
    /// </summary>
    public static SocketsHttpHandler CreateResponseUrlHandler(Uri configuredBase)
    {
        ArgumentNullException.ThrowIfNull(configuredBase);
        var trusted = new List<Uri> { configuredBase };
        if (HttpClient.DefaultProxy.GetProxy(configuredBase) is { } proxy)
        {
            trusted.Add(proxy);
        }

        return SafeMediaHttpHandler.Create(trustedOrigins: trusted);
    }

    /// <summary>
    /// Sends the request under its own deadline and reads the body within <see cref="MaxResponseBytes"/>.
    /// Throws <see cref="OutboundHttpTimeoutException"/> when the deadline passes before the caller cancelled, and
    /// <see cref="OutboundHttpResponseTooLargeException"/> when the body is too large.
    /// </summary>
    public static async Task<OutboundHttpResponse> SendAsync(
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
            return new OutboundHttpResponse(response.StatusCode, body, response.Headers);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OutboundHttpTimeoutException("The channel request timed out.");
        }
    }

    /// <summary>
    /// True when the failure happened before a connection to the server existed, so a write was certainly not applied.
    /// Any other transport failure leaves the outcome of a write unknown.
    /// </summary>
    public static bool IsDefinitelyNotSent(HttpRequestException exception)
        => exception is not OutboundHttpTimeoutException and not OutboundHttpResponseTooLargeException
            && exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    /// <summary>Removes the given secrets and any <c>access_token</c>, <c>upload_id</c>, <c>Bearer</c> or <c>OAuth</c> credential from the text.</summary>
    public static string Redact(string text, params string?[] secrets)
    {
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
            }
        }

        text = TokenField().Replace(text, "$1[redacted]");
        return AuthHeader().Replace(text, "$1[redacted]");
    }

    /// <summary>The failure text for a provider body or an exception message: redacted first, then truncated.</summary>
    public static string SafeText(string? text, params string?[] secrets)
    {
        var redacted = Redact(text ?? string.Empty, secrets);
        return redacted.Length <= MaxFailureTextLength ? redacted : redacted[..MaxFailureTextLength];
    }

    private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new OutboundHttpResponseTooLargeException("The channel response exceeded the size limit.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new OutboundHttpResponseTooLargeException("The channel response exceeded the size limit.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    [GeneratedRegex("""((?:access_token|upload_id|client_secret|refresh_token)["']?\s*[:=]\s*["']?)[^"'&\s,}]+""", RegexOptions.IgnoreCase)]
    private static partial Regex TokenField();

    [GeneratedRegex(@"\b((?:Bearer|OAuth)\s+)[^\s""',}]+", RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeader();
}
