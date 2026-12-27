using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Testing.FakeHomeAssistant;

/// <summary>
/// A loopback Home Assistant: the REST API and the WebSocket API over in-memory entities. It records requests and action calls.
/// <see cref="Offline"/>, <see cref="Slow"/> and <see cref="RejectToken"/> are switches the tests flip.
/// </summary>
public sealed partial class FakeHomeAssistantServer : IAsyncDisposable
{
    public const string DefaultToken = "fake-home-assistant-token";

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, FakeHomeEntity> _entities = new(StringComparer.Ordinal);
    private readonly List<FakeHomeRequest> _requests = [];
    private readonly List<FakeHomeServiceCall> _calls = [];
    private readonly List<Connection> _connections = [];
    private readonly Task _loop;
    private volatile bool _offline;
    private volatile bool _rejectToken;
    private int _contexts;

    public FakeHomeAssistantServer()
    {
        (_listener, Origin) = Listen();
        var now = DateTimeOffset.UtcNow;
        foreach (var entity in FakeHomeSamples.Entities())
        {
            _entities[entity.EntityId] = entity with { LastChanged = now, LastUpdated = now, ContextId = NextContext() };
        }

        _loop = Task.Run(AcceptAsync);
    }

    /// <summary>The address, without a trailing slash.</summary>
    public string Origin { get; }

    public Uri BaseUrl => new(Origin);

    public Uri WebSocketUrl => new("ws" + Origin["http".Length..] + "/api/websocket");

    /// <summary>The long lived access token the fake accepts.</summary>
    public string Token { get; set; } = DefaultToken;

    public string Version { get; set; } = "2026.12.3";

    public string TimeZone { get; set; } = "America/Sao_Paulo";

    /// <summary>The home stops answering: open sockets are cut and new requests are dropped without a response.</summary>
    public bool Offline
    {
        get => _offline;
        set
        {
            _offline = value;
            if (value) DropConnections();
        }
    }

    /// <summary>Every answer, REST or WebSocket, waits <see cref="SlowDelay"/> first.</summary>
    public bool Slow { get; set; }

    public TimeSpan SlowDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The token is refused: REST answers 401, the WebSocket answers <c>auth_invalid</c> and open sockets are closed.</summary>
    public bool RejectToken
    {
        get => _rejectToken;
        set
        {
            _rejectToken = value;
            if (value) DropConnections();
        }
    }

    public IReadOnlyList<FakeHomeRequest> Requests
    {
        get { lock (_gate) return [.. _requests]; }
    }

    public IReadOnlyList<FakeHomeServiceCall> Calls
    {
        get { lock (_gate) return [.. _calls]; }
    }

    public IReadOnlyList<FakeHomeEntity> Entities
    {
        get { lock (_gate) return [.. _entities.Values]; }
    }

    public FakeHomeEntity? Find(string entityId)
    {
        lock (_gate) return _entities.GetValueOrDefault(entityId);
    }

    /// <summary>Changes the state of an entity, creating it when new, and tells the subscribers.</summary>
    public FakeHomeEntity SetState(string entityId, string state, JsonObject? attributes = null)
    {
        lock (_gate) return Change(entityId, state, attributes, NextContext());
    }

    public void Remove(string entityId)
    {
        lock (_gate)
        {
            if (_entities.Remove(entityId, out var before) && !before.Disabled) Publish(before, null);
        }
    }

    /// <summary>Cuts every open WebSocket, as a restart of the home would. New connections are accepted.</summary>
    public void DropConnections()
    {
        Connection[] open;
        lock (_gate)
        {
            open = [.. _connections];
            _connections.Clear();
        }

        foreach (var connection in open) connection.Socket.Abort();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        DropConnections();
        _listener.Close();
        await _loop;
        _stopping.Dispose();
    }

    private static (HttpListener Listener, string Origin) Listen()
    {
        for (var attempt = 1; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var origin = $"http://127.0.0.1:{port}";
            var listener = new HttpListener();
            listener.Prefixes.Add(origin + "/");
            try
            {
                listener.Start();
                return (listener, origin);
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close();
            }
        }
    }

    private string NextContext() => $"ctx-{Interlocked.Increment(ref _contexts):D6}";

    // Callers hold _gate, so subscribers see changes in the order they happened.
    private FakeHomeEntity Change(string entityId, string state, JsonObject? attributes, string contextId)
    {
        var now = DateTimeOffset.UtcNow;
        var before = _entities.GetValueOrDefault(entityId);
        var values = (JsonObject)(attributes ?? before?.Attributes ?? []).DeepClone();
        if (before is not null && before.State == state && JsonNode.DeepEquals(before.Attributes, values)) return before;
        var after = (before ?? new FakeHomeEntity(entityId, state)) with
        {
            State = state,
            Attributes = values,
            LastChanged = before is null || before.State != state ? now : before.LastChanged,
            LastUpdated = now,
            ContextId = contextId
        };
        _entities[entityId] = after;
        if (!after.Disabled) Publish(before, after);
        return after;
    }

    private JsonObject Config() => new()
    {
        ["location_name"] = "Fake Home",
        ["time_zone"] = TimeZone,
        ["version"] = Version,
        ["components"] = new JsonArray("api", "websocket_api", "light", "switch", "lock"),
        ["state"] = "RUNNING"
    };

    private JsonArray States()
    {
        lock (_gate)
        {
            return new JsonArray([.. _entities.Values.Where(e => !e.Disabled).Select(e => (JsonNode?)FakeHomeJson.State(e))]);
        }
    }

    /// <summary>Runs a known action on the targeted entities of its domain; other targets are ignored.</summary>
    private (JsonArray Changed, JsonObject? Response, string ContextId) Run(FakeHomeServiceCall call)
    {
        lock (_gate)
        {
            _calls.Add(call);
            var contextId = NextContext();
            var changed = new JsonArray();
            if (FakeHomeServices.ReturnsData(call.Domain, call.Service))
                return (changed, FakeHomeServices.Response(call.EntityIds), contextId);

            foreach (var entityId in call.EntityIds)
            {
                if (!_entities.TryGetValue(entityId, out var entity) || entity.Disabled || entity.Domain != call.Domain) continue;
                var (state, attributes) = FakeHomeServices.Apply(entity, call.Service, call.Data);
                var after = Change(entityId, state, attributes, contextId);
                if (!ReferenceEquals(after, entity)) changed.Add((JsonNode?)FakeHomeJson.State(after));
            }

            return (changed, null, contextId);
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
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
            if (Offline)
            {
                context.Response.Abort();
                return;
            }

            var request = context.Request;
            using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(_stopping.Token);
            var path = request.Url!.AbsolutePath;
            lock (_gate)
            {
                _requests.Add(new FakeHomeRequest(request.HttpMethod, path, request.Url.Query, request.Headers["Authorization"], body));
            }

            if (path == "/api/websocket" && request.IsWebSocketRequest)
            {
                await ServeSocketAsync(context);
                return;
            }

            if (Slow) await Task.Delay(SlowDelay, _stopping.Token);
            if (Offline)
            {
                context.Response.Abort();
                return;
            }

            await RouteAsync(context, path, body);
        }
        catch (Exception)
        {
            context.Response.Abort();
        }
    }

    private async Task RouteAsync(HttpListenerContext context, string path, string body)
    {
        var method = context.Request.HttpMethod;
        if (RejectToken || context.Request.Headers["Authorization"] != "Bearer " + Token)
        {
            await TextAsync(context, 401, "401: Unauthorized");
            return;
        }

        switch (path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            case ["api"] when path == "/api/" && method == "GET":
                await JsonAsync(context, 200, new JsonObject { ["message"] = "API running." });
                break;
            case ["api", "config"] when method == "GET":
                await JsonAsync(context, 200, Config());
                break;
            case ["api", "states"] when method == "GET":
                await JsonAsync(context, 200, States());
                break;
            case ["api", "states", var entityId] when method == "GET":
                if (Find(entityId) is { Disabled: false } entity)
                    await JsonAsync(context, 200, FakeHomeJson.State(entity));
                else
                    await JsonAsync(context, 404, new JsonObject { ["message"] = "Entity not found." });
                break;
            case ["api", "services", var domain, var service] when method == "POST":
                await CallOverRestAsync(context, domain, service, body);
                break;
            case ["api", "config" or "states"] or ["api", "states", _] or ["api", "services", _, _]:
                await TextAsync(context, 405, "405: Method Not Allowed");
                break;
            default:
                await TextAsync(context, 404, "404: Not Found");
                break;
        }
    }

    private async Task CallOverRestAsync(HttpListenerContext context, string domain, string service, string body)
    {
        JsonObject data;
        try
        {
            data = body.Length == 0 ? [] : JsonNode.Parse(body) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            await JsonAsync(context, 400, new JsonObject { ["message"] = "Data should be valid JSON." });
            return;
        }

        if (!FakeHomeServices.Exists(domain, service))
        {
            await TextAsync(context, 400, "400: Bad Request");
            return;
        }

        var returnResponse = context.Request.Url!.Query.TrimStart('?').Split('&')
            .Any(part => part.Split('=')[0] == "return_response");
        if (returnResponse != FakeHomeServices.ReturnsData(domain, service))
        {
            await JsonAsync(context, 400, new JsonObject
            {
                ["message"] = returnResponse
                    ? "Service does not support responses. Remove return_response from request."
                    : "Service call requires responses but caller did not ask for responses. Add ?return_response to query parameters."
            });
            return;
        }

        var entityIds = TakeEntityIds(data);
        var (changed, response, _) = Run(new FakeHomeServiceCall(FakeHomeTransport.Rest, domain, service, entityIds, data, returnResponse));
        await JsonAsync(context, 200, returnResponse
            ? new JsonObject { ["changed_states"] = changed, ["service_response"] = response }
            : changed);
    }

    private static List<string> TakeEntityIds(JsonObject data)
    {
        var node = data["entity_id"];
        data.Remove("entity_id");
        return node switch
        {
            JsonArray many => [.. many.Select(item => item!.ToString())],
            null => [],
            _ => [node.ToString()]
        };
    }

    private static Task JsonAsync(HttpListenerContext context, int status, JsonNode body)
        => WriteAsync(context, status, "application/json", body.ToJsonString());

    private static Task TextAsync(HttpListenerContext context, int status, string body)
        => WriteAsync(context, status, "text/plain", body);

    private static async Task WriteAsync(HttpListenerContext context, int status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}
