using Lari.AI.Core.Integrations.Mcp;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// What the remote clients share: the validated address, the credential header resolved at the moment of each request, the
/// bounded reading of an answer, JSON-RPC framing and the failure text (which never carries a credential). A request goes out
/// only through <see cref="SendAsync"/>, which refuses an address that did not pass <see cref="McpEndpointPolicy"/> before any
/// credential is resolved, and never follows a redirect.
/// </summary>
public abstract class RemoteMcpClient : IMcpClient, IAsyncDisposable
{
    /// <summary>Protocol versions the clients accept in the answer to <c>initialize</c>, newest first.</summary>
    internal static readonly string[] SupportedProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private const int ErrorBodyBytes = 8 * 1024;

    private readonly Func<CancellationToken, ValueTask<McpAuthHeader?>>? _authenticator;
    private readonly McpRemoteAuthHooks? _hooks;
    private string[] _redactions = [];
    private int _requestId;
    private int _disposed;

    /// <summary>
    /// Creates the client for the server at <paramref name="url"/>. The authenticator, when given, supplies the authorization header of each request.
    /// </summary>
    protected RemoteMcpClient(
        string url,
        string serverName,
        HttpClient http,
        McpEndpointPolicy policy,
        Func<CancellationToken, ValueTask<McpAuthHeader?>>? authenticator,
        McpRemoteAuthHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(policy);
        Policy = policy;
        Http = http;
        ServerName = serverName;
        _authenticator = authenticator;
        _hooks = hooks;
        // A client cannot exist for an address the policy rejects.
        Url = policy.ValidateConfigured(url);
    }

    /// <summary>The HTTP client used for requests.</summary>
    protected HttpClient Http { get; }

    /// <summary>The endpoint policy of the server.</summary>
    protected McpEndpointPolicy Policy { get; }

    /// <summary>The remote options of the policy.</summary>
    protected McpRemoteOptions Options => Policy.Options;

    /// <summary>The address of the server.</summary>
    protected Uri Url { get; }

    /// <summary>Name of the server, for messages.</summary>
    protected string ServerName { get; }

    /// <summary>Time a request may take: the configured timeout in seconds, at least 1.</summary>
    protected TimeSpan RequestTimeout => TimeSpan.FromSeconds(Math.Max(1, Options.RequestTimeoutSeconds));

    /// <summary>Whether the client was disposed.</summary>
    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public abstract Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Sends one JSON-RPC request and returns its <c>result</c>. A JSON-RPC error is thrown with the server's message.</summary>
    protected abstract Task<JsonNode?> SendRequestAsync(string method, JsonObject @params, CancellationToken cancellationToken);

    /// <summary>Ends the connection: the session of the server is closed when the transport has one.</summary>
    protected abstract Task CloseAsync();

    /// <inheritdoc />
    public Task PingAsync(CancellationToken cancellationToken = default)
        => SendRequestAsync("ping", new JsonObject(), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken = default)
        => McpPagedList.ReadAllAsync(
            request => SendRequestAsync("tools/list", request, cancellationToken),
            McpResponseParser.Tools,
            Options.MaxListPages,
            pages => LogListBound("tools/list", pages));

    /// <inheritdoc />
    public Task<McpToolCallResult> CallToolAsync(string name, JsonNode? arguments, CancellationToken cancellationToken = default)
        => CallToolAsync(name, arguments, null, cancellationToken);

    /// <inheritdoc />
    public async Task<McpToolCallResult> CallToolAsync(string name, JsonNode? arguments, JsonObject? meta, CancellationToken cancellationToken)
    {
        var request = new JsonObject { ["name"] = name, ["arguments"] = arguments?.DeepClone() };
        if (meta is not null)
        {
            request["_meta"] = meta.DeepClone();
        }

        return McpResponseParser.ToolCall(await SendRequestAsync("tools/call", request, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken = default)
        => McpPagedList.ReadAllAsync(
            request => SendRequestAsync("resources/list", request, cancellationToken),
            McpResponseParser.Resources,
            Options.MaxListPages,
            pages => LogListBound("resources/list", pages));

    /// <summary>The logger of the factory that created the client, when it has one.</summary>
    internal Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    private void LogListBound(string method, int pages)
        => Logger?.LogWarning(
            "MCP server '{ServerName}' still had more pages after {Pages} pages of {Method}; the rest is not listed. Raise {Section}:MaxListPages if the server really has that many.",
            ServerName, pages, method, McpRemoteOptions.ConfigurationSection);

    /// <inheritdoc />
    public async Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default)
        => (await SendRequestAsync("resources/read", new JsonObject { ["uri"] = uri }, cancellationToken).ConfigureAwait(false))
            ?["contents"]?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Closing is best effort: the server may be gone already.
        }
    }

    /// <inheritdoc />
    public void Dispose()
        => Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();

    /// <summary>Throws <see cref="ObjectDisposedException"/> when the client was disposed.</summary>
    protected void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(IsDisposed, this);

    /// <summary>Returns the next JSON-RPC request id.</summary>
    protected int NextRequestId() => Interlocked.Increment(ref _requestId);

    /// <summary>Builds the parameters of the <c>initialize</c> request for the protocol version.</summary>
    protected static JsonObject InitializeParams(string protocolVersion) => new()
    {
        ["protocolVersion"] = protocolVersion,
        ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject
        {
            ["name"] = "LARI-Client",
            ["version"] = StdioMcpClient.ResolvePackageVersion()
        }
    };

    /// <summary>Builds a JSON-RPC message; without an id it is a notification.</summary>
    protected static string Frame(int? id, string method, JsonObject? @params)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0" };
        if (id is { } value)
        {
            message["id"] = value;
        }

        message["method"] = method;
        message["params"] = @params?.DeepClone() ?? new JsonObject();
        return message.ToJsonString();
    }

    /// <summary>The reply to a request the server sent: an empty result to <c>ping</c>, otherwise "method not found".</summary>
    protected static string ReplyToServerRequest(JsonNode request)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone() };
        if (request["method"]?.ToString() == "ping")
        {
            reply["result"] = new JsonObject();
        }
        else
        {
            reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
        }

        return reply.ToJsonString();
    }

    /// <summary>Whether the node is a JSON-RPC response (a result or an error, with no method).</summary>
    protected static bool IsResponse(JsonNode? node)
        => node is JsonObject message && !message.ContainsKey("method")
            && (message.ContainsKey("result") || message.ContainsKey("error"));

    /// <summary>Whether the node is a request from the server (it has a method and an id).</summary>
    protected static bool IsServerRequest(JsonNode? node)
        => node is JsonObject message && message["method"] is not null && message["id"] is not null;

    /// <summary>Whether the node carries the request id, as a number or as text.</summary>
    protected static bool IdMatches(JsonNode? node, int id)
        => node?["id"] is JsonValue value
            && ((value.TryGetValue<long>(out var number) && number == id)
                || (value.TryGetValue<string>(out var text) && text == id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Whether the node has no id, or a null one.</summary>
    protected static bool HasNoId(JsonNode? node)
        => node is JsonObject message && (!message.TryGetPropertyValue("id", out var id) || id is null);

    /// <summary>Returns the <c>result</c> of a JSON-RPC answer, or throws the error of the server with its message.</summary>
    protected JsonNode? ExtractResult(JsonNode answer)
    {
        if (answer["error"] is { } error)
        {
            throw new McpRemoteException(Safe(error["message"]?.ToString()) is { Length: > 0 } text
                ? text
                : $"MCP server '{ServerName}' answered with an error.");
        }

        return answer["result"]?.DeepClone();
    }

    /// <summary>
    /// Parses the text as JSON. Throws <see cref="McpRemoteException"/> when it is not valid JSON.
    /// </summary>
    protected JsonNode ParseJson(string text)
    {
        try
        {
            return JsonNode.Parse(text) ?? throw new JsonException("empty");
        }
        catch (JsonException)
        {
            throw new McpRemoteException($"MCP server '{ServerName}' sent a message that is not valid JSON.");
        }
    }

    /// <summary>Failure text: the credential is removed, and the text is bounded.</summary>
    protected string Safe(string? text) => OutboundHttp.SafeText(text, _redactions);

    /// <summary>Creates the exception for a request that timed out.</summary>
    protected McpRemoteException TimeoutFailure()
        => new($"MCP server '{ServerName}' did not answer within {RequestTimeout.TotalSeconds:0} seconds.", isTimeout: true);

    /// <summary>
    /// Creates a token that is cancelled by the caller's token or after <see cref="RequestTimeout"/>.
    /// </summary>
    protected CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(RequestTimeout);
        return source;
    }

    /// <summary>
    /// Sends <paramref name="request"/>, which must be addressed to <paramref name="validated"/> (an address that passed the
    /// policy). The credential is resolved only after that check, so it cannot reach an address the policy rejects. A redirect
    /// is an error and is not followed.
    /// </summary>
    protected async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Uri validated, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(request.RequestUri, validated))
        {
            throw new InvalidOperationException("A request to an address that did not pass the MCP endpoint policy was refused.");
        }

        // The body is kept so the request can be repeated once after a token refresh.
        byte[]? body = _hooks?.OnUnauthorized is not null && request.Content is not null
            ? await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var response = await SendOnceAsync(request, cancellationToken).ConfigureAwait(false);
        if (_hooks is null)
        {
            return response;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized && _hooks.OnUnauthorized is { } onUnauthorized)
        {
            bool refreshed;
            try
            {
                refreshed = await onUnauthorized(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            if (refreshed)
            {
                response.Dispose();
                var repeat = CloneRequest(request, body, validated);
                return await SendOnceAsync(repeat, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (response.StatusCode == HttpStatusCode.Forbidden && _hooks.OnInsufficientScope is { } onScope
            && InsufficientScope(response) is { } scopes)
        {
            await onScope(scopes, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage original, byte[]? body, Uri validated)
    {
        var clone = new HttpRequestMessage(original.Method, validated);
        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (body is not null)
        {
            var content = new ByteArrayContent(body);
            foreach (var header in original.Content!.Headers)
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Content = content;
        }

        return clone;
    }

    /// <summary>The scopes of a <c>403</c> whose challenge says <c>insufficient_scope</c>; <c>null</c> for any other <c>403</c>.</summary>
    private static IReadOnlyList<string>? InsufficientScope(HttpResponseMessage response)
    {
        var values = response.Headers.TryGetValues("WWW-Authenticate", out var headers) ? headers : [];
        var challenge = OAuth.McpOAuthChallenge.FirstBearer(values);
        return challenge is { Error: "insufficient_scope" } ? OAuth.McpOAuthUris.SplitScopes(challenge.Scope) : null;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_authenticator is not null)
        {
            var header = await _authenticator(cancellationToken).ConfigureAwait(false);
            if (header is not null)
            {
                _redactions = [header.Secret, header.Value];
                request.Headers.Remove(header.Name);
                if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value))
                {
                    throw new InvalidOperationException("The authentication header of this MCP server cannot be sent.");
                }
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            // The reason (a refused address, a refused connection) is usually in the inner exceptions.
            var reasons = new List<string>();
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (!string.IsNullOrWhiteSpace(current.Message) && !reasons.Contains(current.Message))
                {
                    reasons.Add(current.Message);
                }
            }

            throw new McpRemoteException($"MCP server '{ServerName}' could not be reached: {Safe(string.Join(" ", reasons))}");
        }

        if ((int)response.StatusCode is >= 300 and < 400)
        {
            response.Dispose();
            throw new McpRemoteException(
                $"MCP server '{ServerName}' answered with a redirect, which is not followed. Configure the final address.");
        }

        return response;
    }

    /// <summary>The failure for a response with an error status; the body is read only to find a JSON-RPC error message.</summary>
    protected async Task<McpRemoteException> FailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var code = (int)response.StatusCode;
        var text = _hooks is not null && code == 401
            ? $"MCP server '{ServerName}' rejected the access token (HTTP 401) even after a refresh. An administrator may need to authorize it again."
            : _hooks is not null && code == 403 && InsufficientScope(response) is not null
                ? $"MCP server '{ServerName}' needs more permissions than were granted (insufficient_scope). An administrator must authorize it again with a larger scope set."
                : code is 401 or 403
                    ? $"MCP server '{ServerName}' rejected the request (HTTP {code}). Check the authentication of the server."
                    : $"MCP server '{ServerName}' answered HTTP {code}.";
        try
        {
            var body = await ReadBoundedAsync(response.Content, ErrorBodyBytes, cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(body)?["error"]?["message"]?.ToString() is { Length: > 0 } message)
            {
                text += " " + Safe(message);
            }
        }
        catch (Exception exception) when (exception is JsonException or McpRemoteException or IOException or HttpRequestException)
        {
            // The status alone is the answer.
        }

        return new McpRemoteException(text);
    }

    /// <summary>Reads a body of at most <paramref name="maxBytes"/>; a longer one is an error.</summary>
    protected async Task<string> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } length && length > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw TooLarge(maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Creates the exception for an answer longer than <paramref name="maxBytes"/>.</summary>
    protected McpRemoteException TooLarge(int maxBytes)
        => new($"MCP server '{ServerName}' answered with more than {maxBytes} bytes.");

    /// <summary>Whether the response has the media type (ignoring case).</summary>
    protected static bool IsMediaType(HttpResponseMessage response, string mediaType)
        => string.Equals(response.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the protocol version is one the client supports.</summary>
    protected static bool IsSupportedVersion(string? version)
        => version is not null && SupportedProtocolVersions.Contains(version, StringComparer.Ordinal);
}
