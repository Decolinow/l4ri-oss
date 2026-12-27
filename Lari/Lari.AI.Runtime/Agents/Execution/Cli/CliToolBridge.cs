using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// A per-attempt MCP server on the loopback interface. A CLI connects to it with a random bearer token
/// that exists only for this attempt, and every call is forwarded to the host's <see cref="IAgentToolGateway"/>,
/// which re-applies tenant, exposure, authorization and limits. It speaks the JSON-RPC subset of the
/// streamable HTTP transport that tool use needs (initialize, ping, tools/list, tools/call).
/// </summary>
public sealed class CliToolBridge : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxConnections = 16;
    private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly string[] SupportedProtocols = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private readonly IAgentToolGateway _gateway;
    private readonly ILogger? _logger;
    private readonly string? _executionId;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _lifetime;
    private readonly byte[] _token;
    private readonly SemaphoreSlim _concurrency = new(4);
    // Open connections, whatever they are doing: an idle or hostile client cannot take unbounded resources.
    private readonly SemaphoreSlim _connections = new(MaxConnections);
    private readonly Task _accept;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _handlers = new();

    private CliToolBridge(IAgentToolGateway gateway, TimeSpan lifetime, ILogger? logger, string? executionId)
    {
        _gateway = gateway;
        _logger = logger;
        _executionId = executionId;
        _token = RandomNumberGenerator.GetBytes(32);
        Token = Convert.ToHexString(_token);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/mcp");
        _lifetime = new CancellationTokenSource(lifetime);
        _accept = Task.Run(AcceptLoopAsync);
    }

    /// <summary>The address of the bridge the CLI connects to.</summary>
    public Uri Endpoint { get; }

    /// <summary>Bearer token for this attempt. Hand it to the CLI through its environment only.</summary>
    public string Token { get; }

    /// <summary>The server key the CLI sees; tool names are exposed as <c>mcp__lari__&lt;name&gt;</c> by Claude Code.</summary>
    public const string ServerName = "lari";

    /// <summary>
    /// Starts a bridge when the gateway has at least one tool to offer; returns <c>null</c> otherwise so
    /// that an attempt without tools gets no listener at all.
    /// </summary>
    public static ValueTask<CliToolBridge?> TryStartAsync(
        IAgentToolGateway? gateway, TimeSpan lifetime, CancellationToken cancellationToken)
        => TryStartAsync(gateway, lifetime, null, null, cancellationToken);

    /// <summary>
    /// The same, with a logger that receives the failures the CLI is only told about in general terms, and the id of the
    /// execution (the run) they are logged with.
    /// </summary>
    public static async ValueTask<CliToolBridge?> TryStartAsync(
        IAgentToolGateway? gateway, TimeSpan lifetime, ILogger? logger, string? executionId, CancellationToken cancellationToken)
    {
        if (gateway is null) return null;
        var tools = await gateway.ListAsync(cancellationToken);
        return tools.Count > 0 ? new CliToolBridge(gateway, lifetime, logger, executionId) : null;
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                if (!_connections.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                var handler = Task.Run(() => HandleAsync(client));
                _handlers[handler] = 0;
                _ = handler.ContinueWith(finished => _handlers.TryRemove(finished, out _), TaskScheduler.Default);
            }
        }
        // Stopping the listener while an accept is pending surfaces as one of these, depending on timing.
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 30_000;
                await using var stream = client.GetStream();
                // An idle connection gives its slot back once the read times out.
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                reading.CancelAfter(RequestReadTimeout);
                var request = await ReadRequestAsync(stream, reading.Token);
                var (status, body) = request is null ? (400, null) : await RouteAsync(request, _lifetime.Token);
                var payload = body is null ? [] : Encoding.UTF8.GetBytes(body);
                var head = $"HTTP/1.1 {status} {Reason(status)}\r\nConnection: close\r\nContent-Length: {payload.Length}\r\n"
                    + (body is null ? string.Empty : "Content-Type: application/json\r\n") + "\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _lifetime.Token);
                await stream.WriteAsync(payload, _lifetime.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
            finally
            {
                try { _connections.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private sealed record HttpRequest(string Method, string Path, string? Authorization, string Body);

    private async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>();
        var chunk = new byte[2048];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0 || buffer.Count + read > MaxHeaderBytes + MaxBodyBytes) return null;
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            headerEnd = IndexOfHeaderEnd(buffer);
            if (headerEnd < 0 && buffer.Count > MaxHeaderBytes) return null;
        }

        var lines = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray()).Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;
        string? authorization = null;
        var length = 0;
        var chunked = false;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) authorization = value;
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && (!int.TryParse(value, out length) || length < 0 || length > MaxBodyBytes)) return null;
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (!value.Equals("chunked", StringComparison.OrdinalIgnoreCase)) return null;
                chunked = true;
            }
        }

        // Who is asking is decided from the headers alone: a body is never read for a caller without the token.
        if (!IsAuthorized(authorization)) return new HttpRequest(requestLine[0], requestLine[1], authorization, string.Empty);

        var bodyStart = headerEnd + 4;
        if (chunked)
        {
            byte[]? decoded;
            while (!TryDecodeChunked(buffer, bodyStart, out decoded))
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0 || buffer.Count - bodyStart > MaxBodyBytes * 2) return null;
                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            }
            return decoded is null ? null : new HttpRequest(requestLine[0], requestLine[1], authorization, Encoding.UTF8.GetString(decoded));
        }

        while (buffer.Count - bodyStart < length)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) return null;
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
        }

        var body = Encoding.UTF8.GetString(buffer.GetRange(bodyStart, length).ToArray());
        return new HttpRequest(requestLine[0], requestLine[1], authorization, body);
    }

    /// <summary>
    /// Decodes a chunked body that is complete in the buffer. Returns false while more bytes are needed;
    /// when the framing is invalid or too large it returns true with a null body so the caller rejects it.
    /// </summary>
    private static bool TryDecodeChunked(List<byte> buffer, int start, out byte[]? body)
    {
        body = null;
        var result = new List<byte>();
        var position = start;
        while (true)
        {
            var lineEnd = -1;
            for (var i = position; i + 1 < buffer.Count; i++)
                if (buffer[i] == '\r' && buffer[i + 1] == '\n') { lineEnd = i; break; }
            if (lineEnd < 0) return false;
            var sizeText = Encoding.ASCII.GetString(buffer.GetRange(position, lineEnd - position).ToArray());
            var semicolon = sizeText.IndexOf(';');
            if (semicolon >= 0) sizeText = sizeText[..semicolon];
            if (!int.TryParse(sizeText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                return true;
            position = lineEnd + 2;
            if (size == 0)
            {
                // Trailers are ignored; the body ends at the terminating blank line.
                body = result.ToArray();
                return true;
            }
            if (result.Count + size > MaxBodyBytes) return true;
            if (buffer.Count < position + size + 2) return false;
            result.AddRange(buffer.GetRange(position, size));
            position += size + 2;
        }
    }

    private static int IndexOfHeaderEnd(List<byte> buffer)
    {
        for (var i = 0; i + 3 < buffer.Count; i++)
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n') return i;
        return -1;
    }

    private async Task<(int Status, string? Body)> RouteAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await RouteCoreAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The text of an internal failure is not handed to the CLI.
            _logger?.LogError(ex, "CLI tool bridge request of execution {ExecutionId} failed.", _executionId);
            return (200, Error(RequestId(request.Body), -32603, "Internal error."));
        }
    }

    private async Task<(int Status, string? Body)> RouteCoreAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!IsAuthorized(request.Authorization)) return (401, null);
        if (request.Path != "/mcp") return (404, null);
        if (request.Method != "POST") return (405, null);

        JsonNode? message;
        try { message = JsonNode.Parse(request.Body); }
        catch (JsonException) { return (200, Error(null, -32700, "Parse error.")); }
        if (message is not JsonObject call) return (200, Error(null, -32600, "Batches are not supported."));

        var id = call["id"]?.DeepClone();
        var method = AsText(call["method"], out var methodIsText);
        if (!methodIsText) return (200, Error(id, -32600, "Invalid request."));
        // A message without an id is a notification: acknowledge it without a body.
        if (id is null) return (202, null);

        switch (method)
        {
            case "initialize":
                var requested = AsText(call["params"]?["protocolVersion"], out _);
                return (200, Result(id, new JsonObject
                {
                    ["protocolVersion"] = Array.IndexOf(SupportedProtocols, requested) >= 0 ? requested : SupportedProtocols[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = "1" }
                }));
            case "ping":
                return (200, Result(id, new JsonObject()));
            case "tools/list":
                return (200, Result(id, new JsonObject { ["tools"] = await ListToolsAsync(cancellationToken) }));
            case "tools/call":
                return (200, await CallToolAsync(id, call["params"] as JsonObject, cancellationToken));
            default:
                return (200, Error(id, -32601, "Method not found."));
        }
    }

    // The id of the request being answered, so the CLI can tell which of its calls failed.
    private static JsonNode? RequestId(string body)
    {
        try { return (JsonNode.Parse(body) as JsonObject)?["id"]?.DeepClone(); }
        catch (JsonException) { return null; }
    }

    private bool IsAuthorized(string? header)
    {
        if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var presented = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(presented, Encoding.UTF8.GetBytes(Token));
    }

    private async Task<JsonArray> ListToolsAsync(CancellationToken cancellationToken)
    {
        var tools = new JsonArray();
        foreach (var tool in await _gateway.ListAsync(cancellationToken))
        {
            var schema = JsonNode.Parse(tool.InputSchemaJson ?? ToolSchemaFromParameters.Build(tool.Parameters));
            tools.Add(new JsonObject { ["name"] = ProviderToolNameChatClient.Safe(tool.Name), ["description"] = tool.Description, ["inputSchema"] = schema });
        }
        return tools;
    }

    private async Task<string> CallToolAsync(JsonNode id, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var name = AsText(parameters?["name"], out _);
        if (string.IsNullOrWhiteSpace(name)) return Error(id, -32602, "Tool name is required.");
        var arguments = parameters?["arguments"] is JsonObject args ? args.ToJsonString() : "{}";

        await _concurrency.WaitAsync(cancellationToken);
        try
        {
            name = (await _gateway.ListAsync(cancellationToken))
                .FirstOrDefault(tool => ProviderToolNameChatClient.Safe(tool.Name) == name)?.Name ?? name;
            var outcome = await _gateway.CallAsync(name, arguments, cancellationToken);
            return Result(id, new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = outcome.Text }),
                ["isError"] = outcome.IsError
            });
        }
        // A tool that throws (its own time limit included) is answered with the request id, not with a closed connection.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogError(ex, "Tool {ToolName} of execution {ExecutionId} failed in the CLI tool bridge.", name, _executionId);
            return Error(id, -32603, "Internal error.");
        }
        finally
        {
            _concurrency.Release();
        }
    }

    // A field of the wrong type is a malformed request: it yields null text instead of an exception.
    private static string? AsText(JsonNode? node, out bool valid)
    {
        if (node is null) { valid = true; return null; }
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) { valid = true; return text; }
        valid = false;
        return null;
    }

    private static string Result(JsonNode id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        }.ToJsonString();

    private static string Reason(int status) => status switch
    {
        200 => "OK", 202 => "Accepted", 400 => "Bad Request", 401 => "Unauthorized",
        404 => "Not Found", 405 => "Method Not Allowed", _ => "Error"
    };

    /// <summary>How long a call that is already running may take to finish when the bridge is disposed.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    /// <summary>Stops the bridge and releases its resources.</summary>
    public async ValueTask DisposeAsync()
    {
        // No new connections, then a bounded wait for the calls in flight, so their response and the events they produce are
        // not lost; only after that is everything that is still running cancelled.
        _listener.Stop();
        try { await Task.WhenAll(_handlers.Keys).WaitAsync(ShutdownGrace); }
        catch (Exception) { }
        await _lifetime.CancelAsync();
        try { await _accept; } catch (OperationCanceledException) { }
        _lifetime.Dispose();
        _concurrency.Dispose();
        _connections.Dispose();
    }
}
