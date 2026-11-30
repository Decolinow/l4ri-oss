using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// MCP Streamable HTTP. Every JSON-RPC message is POSTed to the one endpoint. The server answers a request with a JSON body or
/// with an event stream that ends with the answer; a session it opens (the <c>Mcp-Session-Id</c> header of the answer to
/// <c>initialize</c>) is sent back on every later request, together with <c>MCP-Protocol-Version</c> (the version the server
/// chose), and ended with a <c>DELETE</c> when the client is disposed.
/// </summary>
/// <remarks>
/// Reconnect rule: when the server answers <c>404</c> to a request that carried a session, the session has expired. The client
/// runs <c>initialize</c> again and repeats that one request, once. A second <c>404</c>, a timeout or any other failure is the
/// request's failure; nothing is retried in a loop. Requests are serialised. The optional GET stream for messages the server
/// starts on its own is not opened.
/// </remarks>
public sealed class StreamableHttpMcpClient : RemoteMcpClient
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _sessionId;
    private string? _protocolVersion;
    private bool _initialized;

    /// <summary>Creates a client for a server that speaks the Streamable HTTP transport.</summary>
    public StreamableHttpMcpClient(
        string url,
        string serverName,
        HttpClient http,
        McpEndpointPolicy policy,
        Func<CancellationToken, ValueTask<McpAuthHeader?>>? authenticator = null,
        McpRemoteAuthHooks? hooks = null)
        : base(url, serverName, http, policy, authenticator, hooks)
    {
    }

    /// <summary>The session the server opened, for tests; <c>null</c> when it has none.</summary>
    internal string? SessionId => _sessionId;

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task<JsonNode?> SendRequestAsync(string method, JsonObject @params, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_initialized)
            {
                throw new InvalidOperationException("The MCP client is not initialized.");
            }

            try
            {
                return await ExchangeAsync(method, @params, initializing: false, cancellationToken).ConfigureAwait(false);
            }
            catch (SessionExpiredException)
            {
                // The server forgot the session: start a new one and repeat this request, once.
                await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await ExchangeAsync(method, @params, initializing: false, cancellationToken).ConfigureAwait(false);
                }
                catch (SessionExpiredException)
                {
                    throw new McpRemoteException($"MCP server '{ServerName}' ended the session again right after it was restarted.");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        _initialized = false;
        _sessionId = null;
        _protocolVersion = null;

        var result = await ExchangeAsync(
            "initialize", InitializeParams(SupportedProtocolVersions[1]), initializing: true, cancellationToken).ConfigureAwait(false);
        var version = result?["protocolVersion"]?.ToString();
        if (!IsSupportedVersion(version))
        {
            throw new McpRemoteException(
                $"MCP server '{ServerName}' chose a protocol version that this client does not support.");
        }

        _protocolVersion = version;
        await PostNotificationAsync("notifications/initialized", cancellationToken).ConfigureAwait(false);
        _initialized = true;
    }

    private async Task<JsonNode?> ExchangeAsync(string method, JsonObject @params, bool initializing, CancellationToken cancellationToken)
    {
        var id = NextRequestId();
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            using var request = BuildPost(Frame(id, method, @params), includeVersion: !initializing);
            using var response = await SendAsync(request, Url, timeout.Token).ConfigureAwait(false);

            if (!initializing && response.StatusCode == HttpStatusCode.NotFound && _sessionId is not null)
            {
                throw new SessionExpiredException();
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await FailureAsync(response, timeout.Token).ConfigureAwait(false);
            }

            if (initializing)
            {
                CaptureSession(response);
            }

            JsonNode answer;
            if (IsMediaType(response, "text/event-stream"))
            {
                answer = await ReadStreamedAnswerAsync(response, id, timeout.Token).ConfigureAwait(false);
            }
            else if (IsMediaType(response, "application/json"))
            {
                answer = await ReadJsonAnswerAsync(response, id, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                throw new McpRemoteException($"MCP server '{ServerName}' answered with a content type that is neither JSON nor an event stream.");
            }

            return ExtractResult(answer);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimeoutFailure();
        }
    }

    private async Task PostNotificationAsync(string method, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            using var request = BuildPost(Frame(null, method, null), includeVersion: true);
            using var response = await SendAsync(request, Url, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw await FailureAsync(response, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimeoutFailure();
        }
    }

    private HttpRequestMessage BuildPost(string body, bool includeVersion)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        AddSessionHeaders(request, includeVersion);
        return request;
    }

    private void AddSessionHeaders(HttpRequestMessage request, bool includeVersion)
    {
        if (_sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        }

        if (includeVersion && _protocolVersion is not null)
        {
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion);
        }
    }

    private void CaptureSession(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            return;
        }

        var id = values.FirstOrDefault();
        // The id goes back into a request header: only visible ASCII, as the specification requires.
        if (string.IsNullOrEmpty(id) || id.Length > 512 || id.Any(character => character is < '!' or > '~'))
        {
            throw new McpRemoteException($"MCP server '{ServerName}' sent a session id that is not valid.");
        }

        _sessionId = id;
    }

    private async Task<JsonNode> ReadJsonAnswerAsync(HttpResponseMessage response, int id, CancellationToken cancellationToken)
    {
        var text = await ReadBoundedAsync(response.Content, Options.MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        var node = ParseJson(text);
        var candidates = node is JsonArray batch ? batch.ToArray() : [node];
        foreach (var candidate in candidates)
        {
            if (IsResponse(candidate) && (IdMatches(candidate, id) || HasNoId(candidate)))
            {
                return candidate!;
            }
        }

        throw new McpRemoteException($"MCP server '{ServerName}' did not answer the request.");
    }

    private async Task<JsonNode> ReadStreamedAnswerAsync(HttpResponseMessage response, int id, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var reader = new McpSseReader(stream, Options.MaxEventBytes, Options.MaxResponseBytes, ServerName);
        while (await reader.ReadEventAsync(cancellationToken).ConfigureAwait(false) is { } sseEvent)
        {
            if (sseEvent.Type != "message")
            {
                continue;
            }

            var node = ParseJson(sseEvent.Data);
            var messages = node is JsonArray batch ? batch.ToArray() : [node];
            foreach (var message in messages)
            {
                if (IsResponse(message) && (IdMatches(message, id) || HasNoId(message)))
                {
                    return message!;
                }

                if (IsServerRequest(message))
                {
                    await ReplyAsync(message!, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        throw new McpRemoteException($"The event stream of MCP server '{ServerName}' ended before it answered the request.");
    }

    // A request the server sent while answering gets a reply, so it does not wait for one. A failure here is not the caller's.
    private async Task ReplyAsync(JsonNode serverRequest, CancellationToken cancellationToken)
    {
        try
        {
            using var request = BuildPost(ReplyToServerRequest(serverRequest), includeVersion: true);
            using var response = await SendAsync(request, Url, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // Best effort: a failed reply does not fail the request that is being answered.
        }
    }

    /// <inheritdoc />
    protected override async Task CloseAsync()
    {
        _initialized = false;
        if (_sessionId is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, Url);
            AddSessionHeaders(request, includeVersion: true);
            // A server may answer 405: it does not let the client end the session, and the session simply expires.
            using var response = await SendAsync(request, Url, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is McpRemoteException or OperationCanceledException or HttpRequestException)
        {
            // Closing is best effort.
        }
        finally
        {
            _sessionId = null;
        }
    }

    private sealed class SessionExpiredException : Exception;
}
