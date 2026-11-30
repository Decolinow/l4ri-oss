using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// The earlier MCP HTTP with SSE transport. The client opens one event stream with a GET. The server announces the address for
/// requests in an <c>endpoint</c> event; the client POSTs each JSON-RPC message there, and the answers arrive on the stream as
/// <c>message</c> events. The announced address is resolved against the address of the stream, must keep its scheme, host and
/// port, and must pass the same operator policy before anything is posted to it, so the credential header never goes to
/// another origin.
/// </summary>
/// <remarks>
/// Reconnect rule: when the stream has ended before a request is sent (the server closed it, or it broke while idle), the
/// client opens a new stream and repeats the handshake, once for that request. A stream that ends while a request waits fails
/// that request (a tool call may already have run, so it is not repeated), and so does a timeout. Nothing is retried in a loop.
/// </remarks>
public sealed class SseMcpClient : RemoteMcpClient
{
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private Connection? _connection;
    private bool _initialized;

    /// <summary>Creates a client for a server that speaks the legacy HTTP+SSE transport.</summary>
    public SseMcpClient(
        string url,
        string serverName,
        HttpClient http,
        McpEndpointPolicy policy,
        Func<CancellationToken, ValueTask<McpAuthHeader?>>? authenticator = null,
        McpRemoteAuthHooks? hooks = null)
        : base(url, serverName, http, policy, authenticator, hooks)
    {
    }

    /// <summary>True while the event stream is open; for tests.</summary>
    internal bool IsConnected => _connection is { Closed: false };

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ConnectAndHandshakeAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task<JsonNode?> SendRequestAsync(string method, JsonObject @params, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!_initialized)
        {
            throw new InvalidOperationException("The MCP client is not initialized.");
        }

        if (_connection is not { Closed: false })
        {
            await ReconnectAsync(cancellationToken).ConfigureAwait(false);
        }

        return await ExchangeAsync(_connection!, method, @params, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_connection is { Closed: false })
            {
                return;
            }

            await ConnectAndHandshakeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task ConnectAndHandshakeAsync(CancellationToken cancellationToken)
    {
        _connection?.Dispose();
        _connection = null;
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await ExchangeAsync(
                connection, "initialize", InitializeParams(SupportedProtocolVersions[^1]), cancellationToken).ConfigureAwait(false);
            if (!IsSupportedVersion(result?["protocolVersion"]?.ToString()))
            {
                throw new McpRemoteException(
                    $"MCP server '{ServerName}' chose a protocol version that this client does not support.");
            }

            await PostAsync(connection, Frame(null, "notifications/initialized", null), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        _connection = connection;
    }

    private async Task<Connection> ConnectAsync(CancellationToken cancellationToken)
    {
        var connection = new Connection();
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            var response = await SendAsync(request, Url, timeout.Token).ConfigureAwait(false);
            connection.Response = response;
            if (!response.IsSuccessStatusCode)
            {
                throw await FailureAsync(response, timeout.Token).ConfigureAwait(false);
            }

            if (!IsMediaType(response, "text/event-stream"))
            {
                throw new McpRemoteException($"MCP server '{ServerName}' did not answer with an event stream.");
            }

            connection.Reader = Task.Run(() => ReadLoopAsync(connection));
            await connection.Endpoint.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return connection;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            connection.Dispose();
            throw new McpRemoteException(
                $"MCP server '{ServerName}' did not announce its message endpoint within {RequestTimeout.TotalSeconds:0} seconds.",
                isTimeout: true);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task ReadLoopAsync(Connection connection)
    {
        Exception? failure = null;
        try
        {
            await using var stream = await connection.Response!.Content.ReadAsStreamAsync(connection.Cancellation.Token).ConfigureAwait(false);
            var reader = new McpSseReader(stream, Options.MaxEventBytes, 0, ServerName);
            while (await reader.ReadEventAsync(connection.Cancellation.Token).ConfigureAwait(false) is { } sseEvent)
            {
                if (sseEvent.Type == "endpoint")
                {
                    if (connection.PostUri is null)
                    {
                        // A rejected address ends the connection before anything is posted to it.
                        connection.PostUri = Policy.ValidateAnnouncedEndpoint(Url, sseEvent.Data);
                        connection.Endpoint.TrySetResult(connection.PostUri);
                    }
                }
                else if (sseEvent.Type == "message")
                {
                    Dispatch(connection, sseEvent.Data);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = exception;
        }
        finally
        {
            connection.Closed = true;
            var reason = failure is McpEndpointRejectedException or McpRemoteException
                ? failure
                : new McpRemoteException(
                    $"The event stream of MCP server '{ServerName}' closed" + (failure is null ? "." : " after a failure."));
            connection.Endpoint.TrySetException(reason);
            foreach (var id in connection.Pending.Keys)
            {
                if (connection.Pending.TryRemove(id, out var waiting))
                {
                    waiting.TrySetException(reason);
                }
            }
        }
    }

    private void Dispatch(Connection connection, string data)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(data);
        }
        catch (System.Text.Json.JsonException)
        {
            // A message that is not JSON cannot be tied to a request.
            return;
        }

        var messages = node is JsonArray batch ? batch.ToArray() : [node];
        foreach (var message in messages)
        {
            if (IsResponse(message))
            {
                if (message!["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var id)
                    && connection.Pending.TryRemove((int)id, out var waiting))
                {
                    waiting.TrySetResult(message);
                }
            }
            else if (IsServerRequest(message))
            {
                _ = ReplyAsync(connection, message!);
            }
        }
    }

    private async Task ReplyAsync(Connection connection, JsonNode serverRequest)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);
            await PostAsync(connection, ReplyToServerRequest(serverRequest), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort: this runs on its own, so nothing may escape it.
        }
    }

    private async Task<JsonNode?> ExchangeAsync(Connection connection, string method, JsonObject @params, CancellationToken cancellationToken)
    {
        var id = NextRequestId();
        var waiting = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = waiting;
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            await PostAsync(connection, Frame(id, method, @params), timeout.Token).ConfigureAwait(false);
            if (connection.Closed && !waiting.Task.IsCompleted)
            {
                // The stream ended before this request was registered with a live reader.
                throw new McpRemoteException($"The event stream of MCP server '{ServerName}' closed.");
            }

            var answer = await waiting.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return ExtractResult(answer);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimeoutFailure();
        }
        finally
        {
            connection.Pending.TryRemove(id, out _);
        }
    }

    private async Task PostAsync(Connection connection, string body, CancellationToken cancellationToken)
    {
        var target = connection.PostUri
            ?? throw new InvalidOperationException("The MCP server has not announced its message endpoint.");
        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        using var response = await SendAsync(request, target, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override async Task CloseAsync()
    {
        _initialized = false;
        var connection = _connection;
        _connection = null;
        if (connection is null)
        {
            return;
        }

        connection.Dispose();
        if (connection.Reader is { } reader)
        {
            await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        }
    }

    private sealed class Connection : IDisposable
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public HttpResponseMessage? Response { get; set; }

        public Task? Reader { get; set; }

        public ConcurrentDictionary<int, TaskCompletionSource<JsonNode>> Pending { get; } = new();

        public TaskCompletionSource<Uri> Endpoint { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool Closed;

        public Uri? PostUri { get; set; }

        public void Dispose()
        {
            Closed = true;
            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            Response?.Dispose();
        }
    }
}
