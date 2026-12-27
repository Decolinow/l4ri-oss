using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Lari.AI.Testing.FakeHomeAssistant;

public sealed partial class FakeHomeAssistantServer
{
    /// <summary>One open socket. Messages leave through one queue, so they keep the order they were produced in.</summary>
    private sealed class Connection(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;

        public Channel<string> Outbox { get; } = Channel.CreateUnbounded<string>();

        /// <summary>Subscriptions to <c>state_changed</c> events, by command id.</summary>
        public HashSet<long> Events { get; } = [];

        /// <summary>Subscriptions to entities, by command id; a <c>null</c> filter means all of them.</summary>
        public Dictionary<long, HashSet<string>?> Entities { get; } = [];

        public long LastId { get; set; }

        public void Send(JsonObject message) => Outbox.Writer.TryWrite(message.ToJsonString());
    }

    private async Task ServeSocketAsync(HttpListenerContext context)
    {
        var accepted = await context.AcceptWebSocketAsync(subProtocol: null);
        using var socket = accepted.WebSocket;
        var connection = new Connection(socket);
        lock (_gate) _connections.Add(connection);
        var sending = SendLoopAsync(connection);
        try
        {
            if (await AuthenticateAsync(connection))
            {
                while (await ReceiveAsync(socket) is { } message)
                {
                    if (Slow) await Task.Delay(SlowDelay, _stopping.Token);
                    Handle(connection, message);
                }
            }

            connection.Outbox.Writer.TryComplete();
            await sending;
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _stopping.Token);
        }
        catch (Exception)
        {
            socket.Abort();
        }
        finally
        {
            connection.Outbox.Writer.TryComplete();
            lock (_gate) _connections.Remove(connection);
        }
    }

    private async Task SendLoopAsync(Connection connection)
    {
        try
        {
            await foreach (var message in connection.Outbox.Reader.ReadAllAsync(_stopping.Token))
            {
                await connection.Socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, _stopping.Token);
            }
        }
        catch (Exception)
        {
            connection.Socket.Abort();
        }
    }

    private async Task<bool> AuthenticateAsync(Connection connection)
    {
        if (Slow) await Task.Delay(SlowDelay, _stopping.Token);
        connection.Send(new JsonObject { ["type"] = "auth_required", ["ha_version"] = Version });
        var message = await ReceiveAsync(connection.Socket);
        if (message is null) return false;
        if (Slow) await Task.Delay(SlowDelay, _stopping.Token);
        var auth = TryParse(message);
        if (!RejectToken && auth?["type"]?.ToString() == "auth" && auth["access_token"]?.ToString() == Token)
        {
            connection.Send(new JsonObject { ["type"] = "auth_ok", ["ha_version"] = Version });
            return true;
        }

        connection.Send(new JsonObject { ["type"] = "auth_invalid", ["message"] = "Invalid access token or password" });
        return false;
    }

    private async Task<string?> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), _stopping.Token);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    private static JsonObject? TryParse(string message)
    {
        try
        {
            return JsonNode.Parse(message) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Handle(Connection connection, string message)
    {
        var command = TryParse(message);
        if (command?["id"] is not JsonValue idValue || !idValue.TryGetValue(out long id) || command["type"]?.ToString() is not { } type)
        {
            connection.Send(Failure(0, "invalid_format", "Message incorrectly formatted."));
            return;
        }

        if (id <= connection.LastId)
        {
            connection.Send(Failure(id, "id_reuse", "Identifier values have to increase."));
            return;
        }

        connection.LastId = id;
        switch (type)
        {
            case "ping":
                connection.Send(new JsonObject { ["id"] = id, ["type"] = "pong" });
                break;
            case "supported_features":
                connection.Send(Success(id, null));
                break;
            case "get_config":
                connection.Send(Success(id, Config()));
                break;
            case "get_states":
                connection.Send(Success(id, States()));
                break;
            case "subscribe_events":
                // Only state_changed events are ever produced; other subscriptions are accepted and stay silent.
                lock (_gate)
                {
                    if (command["event_type"]?.ToString() is null or "state_changed") connection.Events.Add(id);
                    connection.Send(Success(id, null));
                }

                break;
            case "subscribe_entities":
                SubscribeEntities(connection, id, command);
                break;
            case "unsubscribe_events":
                Unsubscribe(connection, id, command);
                break;
            case "call_service":
                CallOverSocket(connection, id, command);
                break;
            case "config/entity_registry/list_for_display":
                connection.Send(Success(id, RegistryForDisplay()));
                break;
            case "config/area_registry/list":
                connection.Send(Success(id, new JsonArray([.. FakeHomeSamples.Areas.Select(area =>
                    (JsonNode?)new JsonObject { ["area_id"] = area.Key, ["name"] = area.Value })])));
                break;
            default:
                connection.Send(Failure(id, "unknown_command", "Unknown command."));
                break;
        }
    }

    private void SubscribeEntities(Connection connection, long id, JsonObject command)
    {
        var filter = command["entity_ids"] is JsonArray ids
            ? ids.Select(item => item!.ToString()).ToHashSet(StringComparer.Ordinal)
            : null;
        lock (_gate)
        {
            connection.Entities[id] = filter;
            connection.Send(Success(id, null));
            var added = new JsonObject();
            foreach (var entity in _entities.Values.Where(e => !e.Disabled && filter?.Contains(e.EntityId) != false))
                added[entity.EntityId] = FakeHomeJson.Compressed(entity);
            connection.Send(Event(id, new JsonObject { ["a"] = added }));
        }
    }

    private void Unsubscribe(Connection connection, long id, JsonObject command)
    {
        lock (_gate)
        {
            var found = command["subscription"] is JsonValue value && value.TryGetValue(out long subscription)
                        && (connection.Events.Remove(subscription) || connection.Entities.Remove(subscription));
            connection.Send(found ? Success(id, null) : Failure(id, "not_found", "Subscription not found."));
        }
    }

    private void CallOverSocket(Connection connection, long id, JsonObject command)
    {
        var domain = command["domain"]?.ToString();
        var service = command["service"]?.ToString();
        if (domain is null || service is null)
        {
            connection.Send(Failure(id, "invalid_format", "Message incorrectly formatted."));
            return;
        }

        if (!FakeHomeServices.Exists(domain, service))
        {
            connection.Send(Failure(id, "not_found", $"Action {domain}.{service} not found."));
            return;
        }

        var returnResponse = command["return_response"] is JsonValue flag && flag.TryGetValue(out bool wanted) && wanted;
        if (returnResponse != FakeHomeServices.ReturnsData(domain, service))
        {
            connection.Send(Failure(id, "service_validation_error", "The action and return_response do not match."));
            return;
        }

        var data = command["service_data"]?.DeepClone() as JsonObject ?? [];
        var entityIds = TakeEntityIds(data);
        if (command["target"]?.DeepClone() is JsonObject target) entityIds.AddRange(TakeEntityIds(target));
        var (_, response, contextId) = Run(new FakeHomeServiceCall(FakeHomeTransport.WebSocket, domain, service, entityIds, data, returnResponse));
        var result = new JsonObject { ["context"] = FakeHomeJson.Context(contextId) };
        if (response is not null) result["response"] = response;
        connection.Send(Success(id, result));
    }

    private JsonObject RegistryForDisplay()
    {
        var entries = new JsonArray();
        lock (_gate)
        {
            foreach (var entity in _entities.Values.Where(e => !e.Disabled))
            {
                var entry = new JsonObject { ["ei"] = entity.EntityId, ["pl"] = entity.Platform };
                if (entity.AreaId is not null) entry["ai"] = entity.AreaId;
                if (entity.Category is not null) entry["ec"] = entity.Category == "config" ? 0 : 1;
                if (entity.Hidden) entry["hb"] = true;
                if (entity.Attributes["friendly_name"] is { } name) entry["en"] = name.ToString();
                entries.Add((JsonNode?)entry);
            }
        }

        return new JsonObject
        {
            ["entity_categories"] = new JsonObject { ["0"] = "config", ["1"] = "diagnostic" },
            ["entities"] = entries
        };
    }

    // Callers hold _gate.
    private void Publish(FakeHomeEntity? before, FakeHomeEntity? after)
    {
        var current = after ?? before!;
        var entityId = current.EntityId;
        foreach (var connection in _connections)
        {
            foreach (var id in connection.Events)
            {
                connection.Send(Event(id, new JsonObject
                {
                    ["event_type"] = "state_changed",
                    ["data"] = new JsonObject
                    {
                        ["entity_id"] = entityId,
                        ["old_state"] = before is null ? null : FakeHomeJson.State(before),
                        ["new_state"] = after is null ? null : FakeHomeJson.State(after)
                    },
                    ["origin"] = "LOCAL",
                    ["time_fired"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    ["context"] = FakeHomeJson.Context(current.ContextId)
                }));
            }

            foreach (var (id, filter) in connection.Entities)
            {
                if (filter?.Contains(entityId) == false) continue;
                var change = after is null
                    ? new JsonObject { ["r"] = new JsonArray((JsonNode?)JsonValue.Create(entityId)) }
                    : before is null
                        ? new JsonObject { ["a"] = new JsonObject { [entityId] = FakeHomeJson.Compressed(after) } }
                        : new JsonObject { ["c"] = new JsonObject { [entityId] = FakeHomeJson.Diff(before, after) } };
                connection.Send(Event(id, change));
            }
        }
    }

    private static JsonObject Success(long id, JsonNode? result)
        => new() { ["id"] = id, ["type"] = "result", ["success"] = true, ["result"] = result };

    private static JsonObject Failure(long id, string code, string message) => new()
    {
        ["id"] = id,
        ["type"] = "result",
        ["success"] = false,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static JsonObject Event(long id, JsonObject payload) => new() { ["id"] = id, ["type"] = "event", ["event"] = payload };
}
