using Lari.AI.Runtime.Security;
using System.Net;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

[Collection(ProcessWideStateCollection.Name)]
public class OutboundHttpPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.10.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")] // cloud metadata endpoint
    [InlineData("169.254.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("100.64.0.1")] // carrier-grade NAT
    [InlineData("::1")]
    [InlineData("fe80::1")] // IPv6 link-local
    [InlineData("fc00::1")] // IPv6 unique-local
    [InlineData("192.0.0.1")] // IETF protocol assignments
    [InlineData("192.0.2.1")] // documentation (TEST-NET-1)
    [InlineData("198.18.0.1")] // benchmarking
    [InlineData("198.19.255.255")] // benchmarking, end of range
    [InlineData("198.51.100.7")] // documentation (TEST-NET-2)
    [InlineData("203.0.113.9")] // documentation (TEST-NET-3)
    [InlineData("224.0.0.1")] // multicast
    [InlineData("239.255.255.250")] // multicast
    [InlineData("240.0.0.1")] // reserved
    [InlineData("255.255.255.255")] // broadcast
    [InlineData("ff02::1")] // IPv6 multicast
    [InlineData("64:ff9b::a00:1")] // NAT64 embedding 10.0.0.1
    [InlineData("2002:a00:1::1")] // 6to4 embedding 10.0.0.1
    [InlineData("2001:db8::1")] // IPv6 documentation
    public void IsBlockedAddress_BlocksPrivateAndLinkLocalRanges(string address)
    {
        Assert.True(OutboundHttpPolicy.IsBlockedAddress(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.15.255.255")] // just outside 172.16.0.0/12
    [InlineData("172.32.0.1")] // just outside 172.16.0.0/12
    [InlineData("198.17.0.1")] // just below 198.18.0.0/15
    [InlineData("198.20.0.1")] // just above 198.18.0.0/15
    [InlineData("192.1.0.1")] // outside 192.0.0.0/24
    [InlineData("192.0.1.1")] // between 192.0.0.0/24 and 192.0.2.0/24
    [InlineData("198.51.101.1")] // next to TEST-NET-2
    [InlineData("203.0.114.1")] // next to TEST-NET-3
    [InlineData("223.255.255.1")] // just below multicast
    [InlineData("64:ff9b::808:808")] // NAT64 embedding 8.8.8.8
    [InlineData("2002:808:808::1")] // 6to4 embedding 8.8.8.8
    [InlineData("2001:4860:4860::8888")] // public IPv6
    public void IsBlockedAddress_AllowsPublicAddresses(string address)
    {
        Assert.False(OutboundHttpPolicy.IsBlockedAddress(IPAddress.Parse(address)));
    }

    [Fact]
    public void CreateSsrfSafeHandler_DoesNotFollowRedirectsAndValidatesConnections()
    {
        using var handler = OutboundHttpPolicy.CreateSsrfSafeHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public void CreateSsrfSafeHandler_DisablesAmbientProxy()
    {
        using var handler = OutboundHttpPolicy.CreateSsrfSafeHandler();

        Assert.False(handler.UseProxy);
    }

    [Fact]
    public async Task SendAsync_PrivateTarget_IsRefusedEvenWhenProxyEnvironmentVariableIsSet()
    {
        // A proxy would make the connection target the proxy address, so the
        // SSRF check would validate the proxy instead of the private target.
        const string proxyVariable = "HTTP_PROXY";
        var previous = Environment.GetEnvironmentVariable(proxyVariable);
        Environment.SetEnvironmentVariable(proxyVariable, "http://203.0.113.10:3128");
        try
        {
            using var client = OutboundHttpPolicy.CreateSsrfSafeHttpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
                client.GetAsync("http://10.0.0.5/latest/meta-data/", cts.Token));

            Assert.Contains("disallowed network address", FlattenMessages(exception));
        }
        finally
        {
            Environment.SetEnvironmentVariable(proxyVariable, previous);
        }
    }

    private static string FlattenMessages(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }
}
