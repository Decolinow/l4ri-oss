using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

/// <summary>One request a fake server received.</summary>
internal sealed record RecordedRequest(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public string? RpcMethod => Body.Length > 0 && Body[0] == '{' ? JsonNode.Parse(Body)?["method"]?.ToString() : null;

    public JsonNode? Rpc => Body.Length > 0 && Body[0] == '{' ? JsonNode.Parse(Body) : null;
}

/// <summary>An in-process HTTP server on a loopback port that records requests and answers through a handler.</summary>
internal class FakeMcpHttpServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly List<RecordedRequest> _requests = [];
    private readonly Task _loop;

    protected FakeMcpHttpServer()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(BaseUri.ToString());
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public Uri BaseUri { get; }

    protected CancellationTokenSource Stopping { get; } = new();

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    protected virtual Task HandleAsync(HttpListenerContext context, RecordedRequest request) => Task.CompletedTask;

    private async Task AcceptAsync()
    {
        while (!Stopping.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(context));
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        try
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync();
            }

            var headers = context.Request.Headers.AllKeys
                .Where(key => key is not null)
                .ToDictionary(key => key!, key => context.Request.Headers[key]!, StringComparer.OrdinalIgnoreCase);
            var request = new RecordedRequest(
                context.Request.HttpMethod, context.Request.Url!.PathAndQuery, headers, body);
            lock (_requests)
            {
                _requests.Add(request);
            }

            await HandleAsync(context, request);
        }
        catch (Exception)
        {
            // The client went away or the server is stopping.
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception)
            {
                // Already closed.
            }
        }
    }

    public static async Task WriteJsonAsync(HttpListenerContext context, JsonNode body, int status = 200, params (string Name, string Value)[] headers)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        foreach (var (name, value) in headers)
        {
            context.Response.Headers[name] = value;
        }

        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
    }

    public static void WriteStatus(HttpListenerContext context, int status, params (string Name, string Value)[] headers)
    {
        context.Response.StatusCode = status;
        foreach (var (name, value) in headers)
        {
            context.Response.Headers[name] = value;
        }

        context.Response.ContentLength64 = 0;
    }

    /// <summary>Starts a chunked event stream; the caller writes events and the server closes it at the end of the handler.</summary>
    public static StreamWriter StartSse(HttpListenerContext context, int status = 200)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/event-stream";
        context.Response.SendChunked = true;
        return new StreamWriter(context.Response.OutputStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
    }

    public static JsonNode Result(JsonNode? id, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result
    };

    public static JsonNode Error(JsonNode? id, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message }
    };

    public virtual async ValueTask DisposeAsync()
    {
        Stopping.Cancel();
        try
        {
            _listener.Abort();
        }
        catch (Exception)
        {
            // Already stopped.
        }

        await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(2)));
    }
}

/// <summary>A Streamable HTTP MCP server: one endpoint, sessions, JSON or event-stream answers.</summary>
internal sealed class FakeStreamableServer : FakeMcpHttpServer
{
    private readonly HashSet<string> _sessions = [];
    private int _sessionCounter;

    public FakeStreamableServer(string path = "/mcp")
    {
        Path = path;
        Url = new Uri(BaseUri, path.TrimStart('/')).ToString();
    }

    public string Path { get; }

    public string Url { get; }

    public string ProtocolVersion { get; set; } = "2025-03-26";

    /// <summary>Answer tools/call with an event stream (a notification first) instead of a JSON body.</summary>
    public bool AnswerCallsAsEventStream { get; set; }

    public bool OpenSession { get; set; } = true;

    public int InitializeCount => Requests.Count(request => request.RpcMethod == "initialize");

    public Func<RecordedRequest, HttpListenerContext, Task<bool>>? Intercept { get; set; }

    public string? LastIssuedSession { get; private set; }

    /// <summary>Forgets every session: the next request that carries one gets 404.</summary>
    public void ExpireSessions()
    {
        lock (_sessions)
        {
            _sessions.Clear();
        }
    }

    protected override async Task HandleAsync(HttpListenerContext context, RecordedRequest request)
    {
        if (Intercept is not null && await Intercept(request, context))
        {
            return;
        }

        if (request.Method == "DELETE")
        {
            WriteStatus(context, 200);
            return;
        }

        var rpc = request.Rpc;
        var method = rpc?["method"]?.ToString();
        var session = request.Header("Mcp-Session-Id");
        if (method != "initialize" && session is not null)
        {
            bool known;
            lock (_sessions)
            {
                known = _sessions.Contains(session);
            }

            if (!known)
            {
                WriteStatus(context, 404);
                return;
            }
        }

        switch (method)
        {
            case "initialize":
                var headers = new List<(string, string)>();
                if (OpenSession)
                {
                    var id = $"session-{Interlocked.Increment(ref _sessionCounter)}";
                    lock (_sessions)
                    {
                        _sessions.Add(id);
                    }

                    LastIssuedSession = id;
                    headers.Add(("Mcp-Session-Id", id));
                }

                await WriteJsonAsync(context, Result(rpc!["id"], new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" }
                }), 200, headers.ToArray());
                break;
            case "notifications/initialized":
                WriteStatus(context, 202);
                break;
            case "ping":
                await WriteJsonAsync(context, Result(rpc!["id"], new JsonObject()));
                break;
            case "tools/list":
                await WriteJsonAsync(context, Result(rpc!["id"], new JsonObject
                {
                    ["tools"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "echo",
                        ["description"] = "Echoes",
                        ["inputSchema"] = new JsonObject { ["type"] = "object" }
                    })
                }));
                break;
            case "tools/call":
                var result = Result(rpc!["id"], new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = "echo:" + rpc["params"]?["arguments"]?["text"]
                    }),
                    ["isError"] = false
                });
                if (AnswerCallsAsEventStream)
                {
                    var writer = StartSse(context);
                    await writer.WriteAsync("event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n");
                    await writer.WriteAsync($": keep-alive\r\nid: 7\r\nevent: message\r\ndata: {result.ToJsonString()}\r\n\r\n");
                }
                else
                {
                    await WriteJsonAsync(context, result);
                }

                break;
            default:
                WriteStatus(context, 400);
                break;
        }
    }
}

/// <summary>A legacy HTTP+SSE MCP server: a GET stream that announces the POST address, and answers that arrive on the stream.</summary>
internal sealed class FakeLegacySseServer : FakeMcpHttpServer
{
    private readonly object _gate = new();
    private readonly List<(StreamWriter Writer, TaskCompletionSource Done)> _streams = [];
    private int _streamCounter;

    public FakeLegacySseServer()
    {
        StreamUrl = new Uri(BaseUri, "sse").ToString();
    }

    public string StreamUrl { get; }

    /// <summary>What the <c>endpoint</c> event carries; <c>{n}</c> is the number of the stream.</summary>
    public string EndpointData { get; set; } = "/messages?session={n}";

    public string ProtocolVersion { get; set; } = "2024-11-05";

    public int StreamCount => Requests.Count(request => request.Method == "GET");

    /// <summary>Ends every open stream, as a server that closes its connection does.</summary>
    public void CloseStreams()
    {
        lock (_gate)
        {
            foreach (var (_, done) in _streams)
            {
                done.TrySetResult();
            }

            _streams.Clear();
        }
    }

    /// <summary>Do not answer requests that arrive on the stream (the client waits).</summary>
    public bool Silent { get; set; }

    protected override async Task HandleAsync(HttpListenerContext context, RecordedRequest request)
    {
        if (request.Method == "GET")
        {
            var number = Interlocked.Increment(ref _streamCounter);
            var writer = StartSse(context);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _streams.Add((writer, done));
            }

            await writer.WriteAsync(": hello\n\n");
            await writer.WriteAsync("event: endpoint\ndata: " + EndpointData.Replace("{n}", number.ToString()) + "\n\n");
            await Task.WhenAny(done.Task, Task.Delay(Timeout.Infinite, Stopping.Token));
            return;
        }

        var rpc = request.Rpc;
        var method = rpc?["method"]?.ToString();
        if (rpc is null || method is null)
        {
            WriteStatus(context, 400);
            return;
        }

        WriteStatus(context, 202);
        context.Response.Close();
        if (rpc["id"] is null || Silent)
        {
            return;
        }

        JsonNode? answer = method switch
        {
            "initialize" => Result(rpc["id"], new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" }
            }),
            "ping" => Result(rpc["id"], new JsonObject()),
            "tools/list" => Result(rpc["id"], new JsonObject
            {
                ["tools"] = new JsonArray(new JsonObject { ["name"] = "echo", ["description"] = "Echoes", ["inputSchema"] = new JsonObject() })
            }),
            "tools/call" => Result(rpc["id"], new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "echo:" + rpc["params"]?["arguments"]?["text"] }),
                ["isError"] = false
            }),
            _ => Error(rpc["id"], "unknown method")
        };
        StreamWriter? target;
        lock (_gate)
        {
            target = _streams.LastOrDefault().Writer;
        }

        if (target is not null)
        {
            await target.WriteAsync("event: message\ndata: " + answer.ToJsonString() + "\n\n");
        }
    }
}
