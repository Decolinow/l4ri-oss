using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>An answer of an authorization server: the status, the JSON object when there is one, and how long it may be cached.</summary>
public sealed record McpOAuthHttpResponse(int Status, JsonObject? Json, TimeSpan? MaxAge)
{
    /// <summary>Whether the status is 2xx.</summary>
    public bool IsSuccess => Status is >= 200 and <= 299;
}

/// <summary>
/// Sends the requests the host makes because of third-party data: the metadata documents, the registration, token and
/// revocation endpoints. Every address goes through a <see cref="McpEndpointPolicy"/> built for
/// <c>Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts</c> (https, listed host, no private address, no redirect, no ambient
/// proxy), the answer is bounded to <see cref="MaxResponseBytes"/>, and a failure text never carries a token.
/// </summary>
public sealed class McpOAuthHttpClient : IDisposable
{
    /// <summary>Largest metadata or token answer that is read.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    private readonly Lazy<HttpClient> _http;
    private readonly bool _ownsHttp;
    private readonly TimeSpan _timeout;

    /// <summary>Creates the client from the remote options; the HTTP client is created when <c>null</c>.</summary>
    public McpOAuthHttpClient(McpRemoteOptions options, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var view = new McpRemoteOptions
        {
            AllowedHosts = options.OAuth.AllowedAuthorizationServerHosts,
            AllowInsecureLoopback = options.AllowInsecureLoopback,
            RequestTimeoutSeconds = options.RequestTimeoutSeconds
        };
        Policy = new McpEndpointPolicy(view, "authorization server", McpOAuthOptions.HostsKey);
        _ownsHttp = http is null;
        _timeout = TimeSpan.FromSeconds(Math.Max(1, options.RequestTimeoutSeconds));
        _http = new Lazy<HttpClient>(() => http ?? new HttpClient(Policy.CreateHandler(), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        });
    }

    /// <summary>The host policy of authorization server endpoints.</summary>
    public McpEndpointPolicy Policy { get; }

    /// <summary>Sends a GET request to an address already validated by the endpoint policy.</summary>
    public Task<McpOAuthHttpResponse> GetJsonAsync(Uri validated, CancellationToken cancellationToken)
        => SendAsync(new HttpRequestMessage(HttpMethod.Get, validated), cancellationToken);

    /// <summary>Posts a form (RFC 6749 requests). <paramref name="basicCredentials"/> adds <c>Authorization: Basic</c> for a confidential client.</summary>
    public Task<McpOAuthHttpResponse> PostFormAsync(
        Uri validated,
        IEnumerable<KeyValuePair<string, string>> form,
        (string Id, string Secret)? basicCredentials,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, validated) { Content = new FormUrlEncodedContent(form) };
        if (basicCredentials is { } credentials)
        {
            var raw = Uri.EscapeDataString(credentials.Id) + ":" + Uri.EscapeDataString(credentials.Secret);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)));
        }

        return SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Sends a POST request with a JSON body to an address already validated by the endpoint policy.
    /// </summary>
    public Task<McpOAuthHttpResponse> PostJsonAsync(Uri validated, JsonObject body, CancellationToken cancellationToken)
        => SendAsync(
            new HttpRequestMessage(HttpMethod.Post, validated) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") },
            cancellationToken);

    /// <summary>Sends a DELETE request with a bearer token (RFC 7592 client deletion) to an address already validated by the endpoint policy.</summary>
    public Task<McpOAuthHttpResponse> DeleteAsync(Uri validated, string bearerToken, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, validated);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return SendAsync(request, cancellationToken);
    }

    private async Task<McpOAuthHttpResponse> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            try
            {
                using var response = await _http.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    throw new McpOAuthException("The authorization server answered with a redirect, which is not followed.");
                }

                var text = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
                JsonObject? json = null;
                if (text.Length > 0 && text.TrimStart()[0] == '{')
                {
                    try
                    {
                        json = JsonNode.Parse(text) as JsonObject;
                    }
                    catch (JsonException)
                    {
                        json = null;
                    }
                }

                return new McpOAuthHttpResponse(status, json, MaxAge(response));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new McpOAuthException("The authorization server did not answer in time.");
            }
            catch (HttpRequestException exception)
            {
                var reasons = new List<string>();
                for (Exception? current = exception; current is not null; current = current.InnerException)
                {
                    if (!string.IsNullOrWhiteSpace(current.Message) && !reasons.Contains(current.Message))
                    {
                        reasons.Add(current.Message);
                    }
                }

                throw new McpOAuthException("The authorization server could not be reached: " + OutboundHttp.SafeText(string.Join(" ", reasons)));
            }
        }
    }

    private static TimeSpan? MaxAge(HttpResponseMessage response)
    {
        var cache = response.Headers.CacheControl;
        if (cache is null)
        {
            return null;
        }

        if (cache.NoStore || cache.NoCache)
        {
            return TimeSpan.Zero;
        }

        return cache.MaxAge;
    }

    private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } length && length > MaxResponseBytes)
        {
            throw new McpOAuthException("The authorization server answered with more than 64 KiB.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new McpOAuthException("The authorization server answered with more than 64 KiB.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp && _http.IsValueCreated)
        {
            _http.Value.Dispose();
        }
    }
}
