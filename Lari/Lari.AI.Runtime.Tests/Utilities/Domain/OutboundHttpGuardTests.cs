using System.Net;
using Lari.AI.Runtime.Security;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class OutboundHttpGuardTests
{
    [Theory]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::127.0.0.1")]
    [InlineData("2001:0:4136:e378:8000:63bf:80ff:fffe")]
    [InlineData("fe80::5efe:10.0.0.1")]
    [InlineData("64:ff9b:1::a00:1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("168.63.129.16")]
    [InlineData("100.100.100.200")]
    public void EmbeddedAndPlatformAddresses_AreBlocked(string address)
        => Assert.True(OutboundHttpPolicy.IsBlockedAddress(IPAddress.Parse(address)));

    [Fact]
    public async Task ARebindingName_IsRefusedWhenOneOfItsAddressesIsPrivate()
    {
        using var client = new HttpClient(OutboundHttpPolicy.CreateSsrfSafeHandler(
            [], (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34"), IPAddress.Loopback])));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("http://rebind.example/", TestContext.Current.CancellationToken));

        Assert.Contains("disallowed network address", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("searxng.tools.svc.cluster.local", "10.43.0.12", false, false)]
    [InlineData("searxng.tools.svc.cluster.local", "10.43.0.12", true, true)]
    [InlineData("searxng.tools.svc.cluster.local", "169.254.169.254", true, false)]
    [InlineData("searxng.tools.svc.cluster.local", "fd00:ec2::254", true, false)]
    [InlineData("searxng.tools.svc.cluster.local", "100.100.100.200", true, false)]
    [InlineData("other.tools.svc.cluster.local", "10.43.0.12", true, false)]
    public async Task APrivateAddress_IsReachableOnlyForAListedHost(string host, string address, bool listed, bool reaches)
    {
        using var client = new HttpClient(OutboundHttpPolicy.CreateSsrfSafeHandler(
            listed ? ["searxng.tools.svc.cluster.local"] : [],
            (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse(address)])));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        // The address is not reachable from the test machine, so an accepted one fails later, on the connection itself.
        var error = await Record.ExceptionAsync(() => client.GetAsync($"http://{host}:9/", timeout.Token));

        Assert.NotNull(error);
        Assert.Equal(!reaches, error.ToString().Contains("disallowed network address", StringComparison.Ordinal));
    }

    [Fact]
    public void Options_ReadTheOperatorListFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Runtime:OutboundHttp:AllowedPrivateHosts:0"] = "searxng",
            ["Lari:Runtime:OutboundHttp:AllowedPrivateHosts:1"] = " 127.0.0.1 "
        }).Build();

        Assert.Equal(["searxng", "127.0.0.1"], OutboundHttpOptions.Read(configuration).AllowedPrivateHosts);
        Assert.Empty(OutboundHttpOptions.Read(null).AllowedPrivateHosts);
    }
}
