using System.Text;
using System.Text.Json.Nodes;
using Lari.AI.Runtime.Integrations.Mcp;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

public sealed class SseMcpClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonNode Args(string text) => new JsonObject { ["text"] = text };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task FullFlow_ReceivesAnswersOnTheStream_AndPostsToTheAnnouncedEndpoint()
    {
        await using var server = new FakeLegacySseServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);

        await client.InitializeAsync(Ct);
        var tools = await client.ListToolsAsync(Ct);
        var call = await client.CallToolAsync("echo", Args("hi"), Ct);
        await client.PingAsync(Ct);

        Assert.Equal("echo", Assert.Single(tools).Name);
        Assert.Contains("echo:hi", call.Content!.ToJsonString());

        var requests = server.Requests;
        var get = requests[0];
        Assert.Equal("GET", get.Method);
        Assert.Equal("/sse", get.PathAndQuery);
        Assert.Contains("text/event-stream", get.Header("Accept"));
        var posts = requests.Skip(1).ToArray();
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/call", "ping"], posts.Select(r => r.RpcMethod));
        Assert.All(posts, post =>
        {
            Assert.Equal("POST", post.Method);
            // The query string the server put in the endpoint event is kept.
            Assert.Equal("/messages?session=1", post.PathAndQuery);
        });
        Assert.Equal("2024-11-05", posts[0].Rpc!["params"]!["protocolVersion"]!.ToString());
    }

    [Fact]
    public async Task AbsoluteEndpointOnTheSameOrigin_IsAccepted()
    {
        await using var server = new FakeLegacySseServer();
        server.EndpointData = new Uri(server.BaseUri, "messages?id=9").ToString();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);

        await client.InitializeAsync(Ct);

        Assert.Equal("/messages?id=9", server.Requests[1].PathAndQuery);
    }

    [Fact]
    public async Task AuthHeader_IsSentOnTheStreamAndOnEveryPost()
    {
        await using var server = new FakeLegacySseServer();
        await using var client = RemoteMcpTestSupport.Sse(
            server.StreamUrl, auth: RemoteMcpTestSupport.Bearer(() => "fake-sse-secret-0001"));

        await client.InitializeAsync(Ct);
        await client.ListToolsAsync(Ct);

        Assert.All(server.Requests, request => Assert.Equal("Bearer fake-sse-secret-0001", request.Header("Authorization")));
        Assert.True(server.Requests.Count >= 4);
    }

    [Fact]
    public async Task EndpointOnAnotherOrigin_IsRefused_AndNothingIsPostedAnywhere()
    {
        await using var other = new FakeLegacySseServer();
        await using var server = new FakeLegacySseServer();
        server.EndpointData = new Uri(other.BaseUri, "messages").ToString();
        await using var client = RemoteMcpTestSupport.Sse(
            server.StreamUrl, auth: RemoteMcpTestSupport.Bearer(() => "fake-sse-secret-0002"));

        var failure = await Assert.ThrowsAsync<McpEndpointRejectedException>(() => client.InitializeAsync(Ct));

        Assert.Contains("different origin", failure.Message);
        Assert.Empty(other.Requests);
        // Only the stream was opened on the first server; no message, and so no credential, was posted.
        Assert.All(server.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Theory]
    [InlineData("//evil.example.test/messages")]
    [InlineData("http://user:pass@127.0.0.1/messages")]
    [InlineData("https://127.0.0.1/messages")]
    [InlineData("")]
    public async Task EndpointThatLeavesTheOriginOrIsInvalid_IsRefused(string endpoint)
    {
        await using var server = new FakeLegacySseServer();
        server.EndpointData = endpoint;
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);

        await Assert.ThrowsAsync<McpEndpointRejectedException>(() => client.InitializeAsync(Ct));

        Assert.All(server.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Fact]
    public async Task EndpointOnAnotherPortOfTheSameHost_IsAnotherOrigin()
    {
        await using var server = new FakeLegacySseServer();
        server.EndpointData = "http://127.0.0.1:1/messages";
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);

        await Assert.ThrowsAsync<McpEndpointRejectedException>(() => client.InitializeAsync(Ct));
    }

    [Fact]
    public async Task StreamThatEndedBeforeARequest_IsReopenedOnce()
    {
        await using var server = new FakeLegacySseServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);
        await client.InitializeAsync(Ct);
        server.CloseStreams();
        await WaitUntilAsync(() => !client.IsConnected);

        var call = await client.CallToolAsync("echo", Args("back"), Ct);

        Assert.Contains("echo:back", call.Content!.ToJsonString());
        Assert.Equal(2, server.StreamCount);
        Assert.Equal(2, server.Requests.Count(request => request.RpcMethod == "initialize"));
    }

    [Fact]
    public async Task StreamThatEndsWhileWaiting_FailsTheRequest_WithoutRepeatingIt()
    {
        await using var server = new FakeLegacySseServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);
        await client.InitializeAsync(Ct);
        server.Silent = true;
        var pending = client.CallToolAsync("echo", Args("lost"), Ct);
        await WaitUntilAsync(() => server.Requests.Any(request => request.RpcMethod == "tools/call"));

        server.CloseStreams();
        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => pending);

        Assert.Contains("closed", failure.Message);
        Assert.Single(server.Requests, request => request.RpcMethod == "tools/call");
        Assert.Equal(1, server.StreamCount);
    }

    [Fact]
    public async Task SlowServer_TimesOut()
    {
        await using var server = new FakeLegacySseServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl, RemoteMcpTestSupport.Loopback(timeoutSeconds: 1));
        await client.InitializeAsync(Ct);
        server.Silent = true;

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.CallToolAsync("echo", Args("x"), Ct));

        Assert.True(failure.IsTimeout);
    }

    [Fact]
    public async Task Cancellation_StopsTheRequest()
    {
        await using var server = new FakeLegacySseServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);
        await client.InitializeAsync(Ct);
        server.Silent = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallToolAsync("echo", Args("x"), cancellation.Token));
    }

    [Fact]
    public async Task RedirectOnTheStream_IsNotFollowed()
    {
        await using var target = new FakeLegacySseServer();
        await using var redirecting = new RedirectingServer(target.StreamUrl);
        await using var client = RemoteMcpTestSupport.Sse(
            redirecting.StreamUrl, auth: RemoteMcpTestSupport.Bearer(() => "fake-sse-secret-0003"));

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("redirect", failure.Message);
        Assert.Empty(target.Requests);
    }

    [Fact]
    public async Task ServerThatNeverAnnouncesAnEndpoint_FailsWithATimeout()
    {
        await using var server = new SilentStreamServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl, RemoteMcpTestSupport.Loopback(timeoutSeconds: 1));

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.True(failure.IsTimeout);
        Assert.Contains("announce", failure.Message);
    }

    [Fact]
    public async Task StreamThatIsNotAnEventStream_IsRefused()
    {
        await using var server = new PlainJsonServer();
        await using var client = RemoteMcpTestSupport.Sse(server.StreamUrl);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("event stream", failure.Message);
    }

    private sealed class RedirectingServer : FakeMcpHttpServer
    {
        private readonly string _target;

        public RedirectingServer(string target) => _target = target;

        public string StreamUrl => new Uri(BaseUri, "sse").ToString();

        protected override Task HandleAsync(System.Net.HttpListenerContext context, RecordedRequest request)
        {
            WriteStatus(context, 302, ("Location", _target));
            return Task.CompletedTask;
        }
    }

    private sealed class SilentStreamServer : FakeMcpHttpServer
    {
        public string StreamUrl => new Uri(BaseUri, "sse").ToString();

        protected override async Task HandleAsync(System.Net.HttpListenerContext context, RecordedRequest request)
        {
            var writer = StartSse(context);
            await writer.WriteAsync(": waiting\n\n");
            await Task.Delay(Timeout.Infinite, Stopping.Token);
        }
    }

    private sealed class PlainJsonServer : FakeMcpHttpServer
    {
        public string StreamUrl => new Uri(BaseUri, "sse").ToString();

        protected override Task HandleAsync(System.Net.HttpListenerContext context, RecordedRequest request)
            => WriteJsonAsync(context, new JsonObject());
    }
}
