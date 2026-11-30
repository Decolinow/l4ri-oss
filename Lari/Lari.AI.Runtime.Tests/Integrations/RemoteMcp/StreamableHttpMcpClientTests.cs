using System.Net;
using System.Text.Json.Nodes;
using Lari.AI.Runtime.Integrations.Mcp;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

internal static class RemoteMcpTestSupport
{
    public static McpRemoteOptions Loopback(int timeoutSeconds = 5) => new()
    {
        AllowedHosts = ["127.0.0.1"],
        AllowInsecureLoopback = true,
        RequestTimeoutSeconds = timeoutSeconds
    };

    public static HttpClient HttpFor(McpEndpointPolicy policy)
        => new(policy.CreateHandler(), disposeHandler: true) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    public static Func<CancellationToken, ValueTask<McpAuthHeader?>> Bearer(Func<string> secret)
        => _ =>
        {
            var value = secret();
            return ValueTask.FromResult<McpAuthHeader?>(new McpAuthHeader("Authorization", "Bearer " + value, value));
        };

    public static Func<CancellationToken, ValueTask<McpAuthHeader?>> ApiKey(string header, Func<string> secret)
        => _ =>
        {
            var value = secret();
            return ValueTask.FromResult<McpAuthHeader?>(new McpAuthHeader(header, value, value));
        };

    public static StreamableHttpMcpClient Streamable(
        string url,
        McpRemoteOptions? options = null,
        Func<CancellationToken, ValueTask<McpAuthHeader?>>? auth = null)
    {
        var policy = new McpEndpointPolicy(options ?? Loopback());
        return new StreamableHttpMcpClient(url, "fake", HttpFor(policy), policy, auth);
    }

    public static SseMcpClient Sse(
        string url,
        McpRemoteOptions? options = null,
        Func<CancellationToken, ValueTask<McpAuthHeader?>>? auth = null)
    {
        var policy = new McpEndpointPolicy(options ?? Loopback());
        return new SseMcpClient(url, "fake", HttpFor(policy), policy, auth);
    }
}

public sealed class StreamableHttpMcpClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonNode Args(string text) => new JsonObject { ["text"] = text };

    [Fact]
    public async Task JsonAnswers_FullFlow_SendsSessionAndTheNegotiatedProtocolVersion()
    {
        await using var server = new FakeStreamableServer { ProtocolVersion = "2025-03-26" };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);

        await client.InitializeAsync(Ct);
        var tools = await client.ListToolsAsync(Ct);
        var call = await client.CallToolAsync("echo", Args("hi"), Ct);
        await client.PingAsync(Ct);

        Assert.Equal("echo", Assert.Single(tools).Name);
        Assert.False(call.IsError);
        Assert.Contains("echo:hi", call.Content!.ToJsonString());

        var requests = server.Requests;
        var initialize = requests[0];
        Assert.Equal("initialize", initialize.RpcMethod);
        Assert.Contains("application/json", initialize.Header("Accept"));
        Assert.Contains("text/event-stream", initialize.Header("Accept"));
        Assert.Null(initialize.Header("Mcp-Session-Id"));
        Assert.Equal("2025-06-18", initialize.Rpc!["params"]!["protocolVersion"]!.ToString());

        var later = requests.Skip(1).ToArray();
        Assert.Equal(["notifications/initialized", "tools/list", "tools/call", "ping"], later.Select(r => r.RpcMethod));
        Assert.All(later, request =>
        {
            Assert.Equal(server.LastIssuedSession, request.Header("Mcp-Session-Id"));
            // The version the server chose, not the one the client asked for.
            Assert.Equal("2025-03-26", request.Header("MCP-Protocol-Version"));
        });
        Assert.Equal(1, server.InitializeCount);
    }

    [Fact]
    public async Task EventStreamAnswer_SkipsNotificationsAndReadsTheResponse()
    {
        await using var server = new FakeStreamableServer { AnswerCallsAsEventStream = true };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);

        var call = await client.CallToolAsync("echo", Args("stream"), Ct);

        Assert.Contains("echo:stream", call.Content!.ToJsonString());
    }

    [Fact]
    public async Task ServerWithoutSession_WorksAndSendsNoSessionHeader()
    {
        await using var server = new FakeStreamableServer { OpenSession = false };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);

        await client.InitializeAsync(Ct);
        await client.ListToolsAsync(Ct);
        await client.DisposeAsync();

        Assert.All(server.Requests, request => Assert.Null(request.Header("Mcp-Session-Id")));
        Assert.DoesNotContain(server.Requests, request => request.Method == "DELETE");
    }

    [Fact]
    public async Task Dispose_EndsTheSessionWithDelete()
    {
        await using var server = new FakeStreamableServer();
        var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);
        var session = server.LastIssuedSession;

        await client.DisposeAsync();

        var delete = Assert.Single(server.Requests, request => request.Method == "DELETE");
        Assert.Equal(session, delete.Header("Mcp-Session-Id"));
    }

    [Fact]
    public async Task ExpiredSession_ReinitializesOnceAndRepeatsTheRequest()
    {
        await using var server = new FakeStreamableServer();
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);
        var first = server.LastIssuedSession;
        server.ExpireSessions();

        var call = await client.CallToolAsync("echo", Args("again"), Ct);

        Assert.Contains("echo:again", call.Content!.ToJsonString());
        Assert.Equal(2, server.InitializeCount);
        Assert.NotEqual(first, server.LastIssuedSession);
        var calls = server.Requests.Where(request => request.RpcMethod == "tools/call").ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(first, calls[0].Header("Mcp-Session-Id"));
        Assert.Equal(server.LastIssuedSession, calls[1].Header("Mcp-Session-Id"));
    }

    [Fact]
    public async Task SessionThatExpiresAgainRightAway_FailsWithoutLooping()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = (request, context) =>
        {
            if (request.RpcMethod == "tools/call")
            {
                // Every call is answered 404, as a server that cannot keep a session.
                FakeMcpHttpServer.WriteStatus(context, 404);
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.Contains("again", failure.Message);
        Assert.Equal(2, server.InitializeCount);
        Assert.Equal(2, server.Requests.Count(request => request.RpcMethod == "tools/call"));
    }

    [Fact]
    public async Task BearerSecret_IsReadForEveryRequest_AndNeverAppearsInFailures()
    {
        const string first = "fake-bearer-one-1234";
        const string second = "fake-bearer-two-5678";
        var current = first;
        await using var server = new FakeStreamableServer();
        await using var client = RemoteMcpTestSupport.Streamable(
            server.Url, auth: RemoteMcpTestSupport.Bearer(() => current));
        await client.InitializeAsync(Ct);
        await client.PingAsync(Ct);
        current = second;
        await client.PingAsync(Ct);

        var authorizations = server.Requests.Select(request => request.Header("Authorization")).ToArray();
        Assert.Equal("Bearer " + first, authorizations[0]);
        Assert.Equal("Bearer " + first, authorizations[^2]);
        Assert.Equal("Bearer " + second, authorizations[^1]);

        // A server that rejects the credential and echoes it back: the failure text has neither the secret nor the header.
        server.Intercept = (request, context) =>
        {
            return FakeMcpHttpServer.WriteJsonAsync(
                context, FakeMcpHttpServer.Error(null, "bad token " + request.Header("Authorization")), 401).ContinueWith(_ => true);
        };
        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.PingAsync(Ct));
        Assert.Contains("401", failure.Message);
        Assert.DoesNotContain(second, failure.Message);
    }

    [Fact]
    public async Task ApiKeySecret_GoesInTheNamedHeader()
    {
        await using var server = new FakeStreamableServer();
        await using var client = RemoteMcpTestSupport.Streamable(
            server.Url, auth: RemoteMcpTestSupport.ApiKey("X-Api-Key", () => "fake-api-key-0001"));

        await client.InitializeAsync(Ct);
        await client.PingAsync(Ct);

        Assert.All(server.Requests, request =>
        {
            Assert.Equal("fake-api-key-0001", request.Header("X-Api-Key"));
            Assert.Null(request.Header("Authorization"));
        });
    }

    [Fact]
    public async Task Redirect_IsNotFollowed_AndNothingReachesTheTarget()
    {
        await using var target = new FakeStreamableServer();
        await using var server = new FakeStreamableServer();
        server.Intercept = (_, context) =>
        {
            FakeMcpHttpServer.WriteStatus(context, 307, ("Location", target.Url));
            return Task.FromResult(true);
        };
        await using var client = RemoteMcpTestSupport.Streamable(
            server.Url, auth: RemoteMcpTestSupport.Bearer(() => "fake-redirect-secret"));

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("redirect", failure.Message);
        Assert.Empty(target.Requests);
    }

    [Fact]
    public async Task BodyAboveTheCap_IsRefused()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, context) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            await FakeMcpHttpServer.WriteJsonAsync(
                context,
                FakeMcpHttpServer.Result(request.Rpc!["id"], new JsonObject { ["content"] = new string('a', 5000) }));
            return true;
        };
        var options = RemoteMcpTestSupport.Loopback();
        options.MaxResponseBytes = 2048;
        await using var client = RemoteMcpTestSupport.Streamable(server.Url, options);
        await client.InitializeAsync(Ct);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.Contains("2048", failure.Message);
    }

    [Fact]
    public async Task EventAboveTheCap_IsRefused()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, context) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            var writer = FakeMcpHttpServer.StartSse(context);
            // One event whose data line is far larger than the bound, never ended by a line break.
            await writer.WriteAsync("data: " + new string('b', 20_000));
            return true;
        };
        var options = RemoteMcpTestSupport.Loopback();
        options.MaxEventBytes = 4096;
        await using var client = RemoteMcpTestSupport.Streamable(server.Url, options);
        await client.InitializeAsync(Ct);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.Contains("4096", failure.Message);
    }

    [Fact]
    public async Task EventStreamThatEndsWithoutAnAnswer_Fails()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, context) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            var writer = FakeMcpHttpServer.StartSse(context);
            await writer.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\n\n");
            return true;
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.Contains("ended", failure.Message);
    }

    [Fact]
    public async Task SlowServer_TimesOut()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, _) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
            return true;
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url, RemoteMcpTestSupport.Loopback(timeoutSeconds: 1));
        await client.InitializeAsync(Ct);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.True(failure.IsTimeout);
    }

    [Fact]
    public async Task Cancellation_StopsTheRequest()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, _) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
            return true;
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallToolAsync("echo", Args("x"), cancellation.Token));
    }

    [Fact]
    public async Task JsonRpcError_ThrowsTheServersMessage()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, context) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            await FakeMcpHttpServer.WriteJsonAsync(context, FakeMcpHttpServer.Error(request.Rpc!["id"], "no such tool"));
            return true;
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.Equal("no such tool", failure.Message);
    }

    [Fact]
    public async Task UnsupportedProtocolVersion_IsRefused()
    {
        await using var server = new FakeStreamableServer { ProtocolVersion = "1999-01-01" };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("protocol version", failure.Message);
    }

    [Fact]
    public async Task RequestBeforeInitialize_IsRefused()
    {
        await using var server = new FakeStreamableServer();
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListToolsAsync(Ct));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ServerRequestInTheStream_IsAnsweredWithMethodNotFound()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = async (request, context) =>
        {
            if (request.RpcMethod != "tools/call")
            {
                return false;
            }

            var writer = FakeMcpHttpServer.StartSse(context);
            await writer.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"id\":\"srv-1\",\"method\":\"sampling/createMessage\",\"params\":{}}\n\n");
            await writer.WriteAsync("data: " + FakeMcpHttpServer.Result(request.Rpc!["id"], new JsonObject { ["content"] = new JsonArray() }).ToJsonString() + "\n\n");
            return true;
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);
        await client.InitializeAsync(Ct);

        await client.CallToolAsync("echo", Args("x"), Ct);

        var reply = Assert.Single(server.Requests, request => request.Body.Contains("\"srv-1\"") && request.Rpc!["method"] is null);
        Assert.Equal(-32601, reply.Rpc!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ConnectionRefused_IsAReadableFailure()
    {
        string url;
        await using (var gone = new FakeStreamableServer())
        {
            url = gone.Url;
        }

        await using var client = RemoteMcpTestSupport.Streamable(url);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("could not be reached", failure.Message);
    }

    [Fact]
    public async Task HttpStatusErrors_NameTheStatusOnly()
    {
        await using var server = new FakeStreamableServer();
        server.Intercept = (_, context) =>
        {
            FakeMcpHttpServer.WriteStatus(context, (int)HttpStatusCode.InternalServerError);
            return Task.FromResult(true);
        };
        await using var client = RemoteMcpTestSupport.Streamable(server.Url);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("HTTP 500", failure.Message);
    }
}
