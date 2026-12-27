using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Lari.AI.Testing.FakeHomeAssistant.Tests;

public sealed class FakeHomeAssistantWebSocketTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static async Task<ClientWebSocket> ConnectAsync(FakeHomeAssistantServer home, bool authenticate = true)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(home.WebSocketUrl, Cancellation);
        Assert.Equal("auth_required", (await ReceiveAsync(socket))["type"]!.ToString());
        if (authenticate)
        {
            await SendAsync(socket, $$"""{"type":"auth","access_token":"{{home.Token}}"}""");
            Assert.Equal("auth_ok", (await ReceiveAsync(socket))["type"]!.ToString());
        }

        return socket;
    }

    private static Task SendAsync(ClientWebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, Cancellation);

    private static async Task<JsonNode> ReceiveAsync(ClientWebSocket socket)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()))!;
        }
    }

    [Fact]
    public async Task Authentication_RefusesARejectedToken()
    {
        await using var home = new FakeHomeAssistantServer { RejectToken = true };
        using var socket = await ConnectAsync(home, authenticate: false);

        await SendAsync(socket, $$"""{"type":"auth","access_token":"{{home.Token}}"}""");

        Assert.Equal("auth_invalid", (await ReceiveAsync(socket))["type"]!.ToString());
    }

    [Fact]
    public async Task PingRegistryAndIdRules()
    {
        await using var home = new FakeHomeAssistantServer();
        using var socket = await ConnectAsync(home);

        await SendAsync(socket, """{"id":1,"type":"ping"}""");
        Assert.Equal("pong", (await ReceiveAsync(socket))["type"]!.ToString());

        await SendAsync(socket, """{"id":2,"type":"config/entity_registry/list_for_display"}""");
        var entries = (await ReceiveAsync(socket))["result"]!["entities"]!.AsArray();
        var lamp = entries.Single(entry => entry!["ei"]!.ToString() == "light.suspicious")!;
        Assert.Equal(FakeHomeSamples.SuspiciousName, lamp["en"]!.ToString());
        Assert.DoesNotContain(entries, entry => entry!["ei"]!.ToString() == "light.disabled");

        await SendAsync(socket, """{"id":2,"type":"ping"}""");
        Assert.Equal("id_reuse", (await ReceiveAsync(socket))["error"]!["code"]!.ToString());
        await SendAsync(socket, """{"id":3,"type":"nothing"}""");
        Assert.Equal("unknown_command", (await ReceiveAsync(socket))["error"]!["code"]!.ToString());
    }

    [Fact]
    public async Task SubscribeEntities_SendsSnapshotThenChanges()
    {
        await using var home = new FakeHomeAssistantServer();
        using var socket = await ConnectAsync(home);

        await SendAsync(socket, """{"id":1,"type":"subscribe_entities","entity_ids":["light.living_room"]}""");
        Assert.True((await ReceiveAsync(socket))["success"]!.GetValue<bool>());
        var snapshot = (await ReceiveAsync(socket))["event"]!["a"]!.AsObject();
        Assert.Equal("off", Assert.Single(snapshot).Value!["s"]!.ToString());

        home.SetState("light.kitchen", "off");
        home.SetState("light.living_room", "on");
        var change = (await ReceiveAsync(socket))["event"]!["c"]!["light.living_room"]!;
        Assert.Equal("on", change["+"]!["s"]!.ToString());

        home.Remove("light.living_room");
        Assert.Equal("light.living_room", (await ReceiveAsync(socket))["event"]!["r"]![0]!.ToString());
    }

    [Fact]
    public async Task CallService_PublishesTheEventAndIsRecorded()
    {
        await using var home = new FakeHomeAssistantServer();
        using var socket = await ConnectAsync(home);
        await SendAsync(socket, """{"id":1,"type":"subscribe_events","event_type":"state_changed"}""");
        await ReceiveAsync(socket);

        await SendAsync(socket, """{"id":2,"type":"call_service","domain":"lock","service":"unlock","target":{"entity_id":"lock.front_door"}}""");

        var changed = await ReceiveAsync(socket);
        Assert.Equal("unlocked", changed["event"]!["data"]!["new_state"]!["state"]!.ToString());
        var result = await ReceiveAsync(socket);
        Assert.True(result["success"]!.GetValue<bool>());
        var call = Assert.Single(home.Calls);
        Assert.Equal(FakeHomeTransport.WebSocket, call.Transport);
        Assert.Equal(["lock.front_door"], call.EntityIds);
    }

    [Fact]
    public async Task Offline_CutsOpenSocketsAndAcceptsAgainLater()
    {
        await using var home = new FakeHomeAssistantServer();
        using var socket = await ConnectAsync(home);

        home.Offline = true;
        await Assert.ThrowsAnyAsync<WebSocketException>(() => ReceiveAsync(socket));
        home.Offline = false;

        using var again = await ConnectAsync(home);
        Assert.Equal(WebSocketState.Open, again.State);
    }
}
