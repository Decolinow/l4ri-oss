using System.Net;
using System.Text;
using Lari.AI.Runtime.Integrations.Mcp;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

public sealed class McpEndpointPolicyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static McpEndpointPolicy Policy(
        string[]? hosts = null, bool loopback = false)
        => new(new McpRemoteOptions { AllowedHosts = hosts ?? ["mcp.example.com"], AllowInsecureLoopback = loopback });

    [Fact]
    public void DefaultDeniesEverything_AndNamesTheSetting()
    {
        var policy = new McpEndpointPolicy(new McpRemoteOptions());

        var failure = Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateConfigured("https://mcp.example.com/mcp"));

        Assert.False(policy.IsEnabled);
        Assert.Contains("Lari:Runtime:Mcp:AllowedHosts", failure.Message);
    }

    [Theory]
    [InlineData("https://mcp.example.com/mcp")]
    [InlineData("https://mcp.example.com:8443/mcp/")]
    [InlineData("https://eu.mcp.example.com/sse")]
    public void ListedHostAndItsSubdomains_AreAccepted(string url)
        => Assert.Equal(url, Policy().ValidateConfigured(url).ToString());

    [Theory]
    [InlineData("https://other.example.com/mcp", "not in")]
    [InlineData("https://evilmcp.example.com.attacker.test/mcp", "not in")]
    [InlineData("http://mcp.example.com/mcp", "https")]
    [InlineData("https://user:pass@mcp.example.com/mcp", "credentials")]
    [InlineData("https://mcp.example.com/mcp?token=abc", "query")]
    [InlineData("https://mcp.example.com/mcp#frag", "query string or a fragment")]
    [InlineData("ftp://mcp.example.com/mcp", "http or https")]
    [InlineData("/relative/path", "absolute")]
    [InlineData("", "required")]
    public void Rejections_NameTheReason(string url, string expected)
    {
        var failure = Assert.Throws<McpEndpointRejectedException>(() => Policy().ValidateConfigured(url));

        Assert.Contains(expected, failure.Message);
        // A message never repeats user info.
        Assert.DoesNotContain("pass", failure.Message.Replace("password", string.Empty), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5001/mcp")]
    [InlineData("http://localhost:5001/mcp")]
    public void HttpLoopback_NeedsTheOptInAndTheExactHostEntry(string url)
    {
        var host = new Uri(url).Host;

        Assert.Equal(url, Policy([host], loopback: true).ValidateConfigured(url).ToString());
        Assert.Throws<McpEndpointRejectedException>(() => Policy([host], loopback: false).ValidateConfigured(url));
        Assert.Throws<McpEndpointRejectedException>(() => Policy(["example.com"], loopback: true).ValidateConfigured(url));
    }

    [Fact]
    public void LoopbackOptIn_DoesNotMakeAnotherHostInsecure()
        => Assert.Throws<McpEndpointRejectedException>(() =>
            Policy(["mcp.example.com", "127.0.0.1"], loopback: true).ValidateConfigured("http://mcp.example.com/mcp"));

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.10")]
    [InlineData("172.16.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    public void PrivateAndMetadataAddresses_AreRefusedEvenWhenListed(string address)
    {
        var failure = Assert.Throws<McpEndpointRejectedException>(() =>
            Policy([address], loopback: true).ValidateConfigured($"https://{address}/mcp"));

        Assert.Contains("disallowed network address", failure.Message);
    }

    [Fact]
    public void LoopbackAddressOverHttps_IsRefusedWithoutTheOptIn()
        => Assert.Throws<McpEndpointRejectedException>(() =>
            Policy(["127.0.0.1"], loopback: false).ValidateConfigured("https://127.0.0.1/mcp"));

    [Fact]
    public void SuffixEntry_NeverCoversLocalhostOrAnIpLiteral()
    {
        var policy = Policy(["localhost", "example.com"], loopback: true);

        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateConfigured("http://sub.localhost:5000/mcp"));
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateConfigured("https://1.2.3.4/mcp"));
    }

    [Fact]
    public void AnnouncedEndpoint_KeepsAQueryButNotAnotherOrigin()
    {
        var policy = Policy(["mcp.example.com"]);
        var stream = new Uri("https://mcp.example.com/sse");

        Assert.Equal(
            "https://mcp.example.com/messages?sessionId=abc",
            policy.ValidateAnnouncedEndpoint(stream, "/messages?sessionId=abc").ToString());
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateAnnouncedEndpoint(stream, "https://evil.test/messages"));
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateAnnouncedEndpoint(stream, "//evil.test/messages"));
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateAnnouncedEndpoint(stream, "https://mcp.example.com:444/messages"));
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateAnnouncedEndpoint(stream, "http://mcp.example.com/messages"));
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateAnnouncedEndpoint(stream, "/messages#frag"));
        Assert.Throws<McpEndpointRejectedException>(() => policy.ValidateAnnouncedEndpoint(stream, "/mess\u0000ages"));
    }

    [Fact]
    public void Options_ReadFromConfiguration_WithRangesAndDeny()
    {
        var empty = McpRemoteOptions.Read(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.Empty(empty.AllowedHosts);
        Assert.False(empty.AllowInsecureLoopback);

        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lari:Runtime:Mcp:AllowedHosts"] = "a.example.com, b.example.com",
                ["Lari:Runtime:Mcp:AllowedHosts:0"] = "c.example.com",
                ["Lari:Runtime:Mcp:AllowInsecureLoopback"] = "true",
                ["Lari:Runtime:Mcp:RequestTimeoutSeconds"] = "900",
                ["Lari:Runtime:Mcp:MaxResponseBytes"] = "10",
                ["Lari:Runtime:Mcp:MaxEventBytes"] = "2048"
            })
            .Build();

        var options = McpRemoteOptions.Read(configuration);

        Assert.Contains("a.example.com", options.AllowedHosts);
        Assert.Contains("c.example.com", options.AllowedHosts);
        Assert.True(options.AllowInsecureLoopback);
        // Values outside their range keep the default.
        Assert.Equal(McpRemoteOptions.DefaultRequestTimeoutSeconds, options.RequestTimeoutSeconds);
        Assert.Equal(McpRemoteOptions.DefaultMaxResponseBytes, options.MaxResponseBytes);
        Assert.Equal(2048, options.MaxEventBytes);
    }

    [Fact]
    public void ClientForARejectedAddress_CannotBeCreated_AndNoCredentialIsResolved()
    {
        var resolved = 0;
        var policy = Policy();
        ValueTask<McpAuthHeader?> Auth(CancellationToken _)
        {
            resolved++;
            return ValueTask.FromResult<McpAuthHeader?>(new McpAuthHeader("Authorization", "Bearer x1234", "x1234"));
        }

        Assert.Throws<McpEndpointRejectedException>(() =>
            new StreamableHttpMcpClient("https://not-listed.example.org/mcp", "s", new HttpClient(), policy, Auth));
        Assert.Throws<McpEndpointRejectedException>(() =>
            new SseMcpClient("http://mcp.example.com/sse", "s", new HttpClient(), policy, Auth));
        Assert.Equal(0, resolved);
    }

    [Fact]
    public async Task NameThatResolvesToLoopback_IsRefusedAtConnectTime_WithoutTheOptIn()
    {
        // "localhost" passes the address check by name (it is listed), but the connection is made to 127.0.0.1/::1, which the
        // handler refuses unless the loopback opt-in is on. The fake server must see nothing.
        await using var server = new FakeStreamableServer();
        var port = new Uri(server.Url).Port;
        var policy = new McpEndpointPolicy(new McpRemoteOptions { AllowedHosts = ["localhost"], RequestTimeoutSeconds = 5 });
        using var client = new StreamableHttpMcpClient(
            $"https://localhost:{port}/mcp", "s", RemoteMcpTestSupport.HttpFor(policy), policy);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync(Ct));

        Assert.Contains("disallowed network address", failure.Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task SharedHandler_DoesNotFollowRedirectsAndIgnoresTheAmbientProxy()
    {
        var policy = Policy();
        using var handler = policy.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        await Task.CompletedTask;
    }
}

public sealed class McpSseReaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A stream that returns one byte per read, to cross every buffer boundary.</summary>
    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length) { return 0; }
            buffer[offset] = data[_position++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length) { return ValueTask.FromResult(0); }
            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static McpSseReader Reader(string text, int maxEvent = 1024, long maxTotal = 0)
        => new(new TrickleStream(Encoding.UTF8.GetBytes(text)), maxEvent, maxTotal, "fake");

    [Fact]
    public async Task ReadsEventsWithAnyLineEnding_Comments_AndMultilineData()
    {
        var reader = Reader(
            "﻿: comment\r\nevent: endpoint\r\ndata: /m?x=1\r\n\r\n"
            + "data: one\rdata: two\r\rid: 9\ndata:three\n\n"
            + "event: message\ndata\n\n");

        var first = await reader.ReadEventAsync(Ct);
        var second = await reader.ReadEventAsync(Ct);
        var third = await reader.ReadEventAsync(Ct);
        var fourth = await reader.ReadEventAsync(Ct);
        var end = await reader.ReadEventAsync(Ct);

        Assert.Equal(("endpoint", "/m?x=1"), (first!.Type, first.Data));
        Assert.Equal(("message", "one\ntwo"), (second!.Type, second.Data));
        Assert.Equal(("message", "three", "9"), (third!.Type, third.Data, third.Id));
        // A data field without a value is an event with empty data.
        Assert.Equal(("message", string.Empty), (fourth!.Type, fourth.Data));
        Assert.Null(end);
    }

    [Fact]
    public async Task EventCutOffByTheEndOfTheStream_IsDropped()
    {
        var reader = Reader("data: complete\n\ndata: partial");

        Assert.Equal("complete", (await reader.ReadEventAsync(Ct))!.Data);
        Assert.Null(await reader.ReadEventAsync(Ct));
    }

    [Fact]
    public async Task LineLongerThanTheEventBound_IsRefusedBeforeItIsHeldInFull()
    {
        var reader = Reader("data: " + new string('x', 5000), maxEvent: 256);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(() => reader.ReadEventAsync(Ct));

        Assert.Contains("256", failure.Message);
    }

    [Fact]
    public async Task ManyLinesThatTogetherExceedTheEventBound_AreRefused()
    {
        var reader = Reader(string.Concat(Enumerable.Repeat("data: " + new string('y', 50) + "\n", 20)) + "\n", maxEvent: 300);

        await Assert.ThrowsAsync<McpRemoteException>(() => reader.ReadEventAsync(Ct));
    }

    [Fact]
    public async Task TotalBound_StopsALongStream()
    {
        var reader = Reader(string.Concat(Enumerable.Repeat("data: z\n\n", 100)), maxEvent: 256, maxTotal: 100);

        var failure = await Assert.ThrowsAsync<McpRemoteException>(async () =>
        {
            while (await reader.ReadEventAsync(Ct) is not null)
            {
            }
        });

        Assert.Contains("100", failure.Message);
    }
}
