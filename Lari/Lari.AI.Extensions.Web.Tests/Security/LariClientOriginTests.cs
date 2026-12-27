using System.Net;
using Lari.AI.Core.Identity.Auditing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class LariClientOriginTests
{
    [Theory]
    [InlineData("10.42.0.5", "203.0.113.7", "203.0.113.7")]
    [InlineData("10.42.0.5", "203.0.113.8", "203.0.113.8")]
    [InlineData("192.0.2.1", "203.0.113.7", "192.0.2.1")]
    // The node's translated address is inside the trusted range and is an exception: what it claims is ignored.
    [InlineData("10.42.0.1", "203.0.113.7", "10.42.0.1")]
    [InlineData("::ffff:10.42.0.1", "203.0.113.7", "10.42.0.1")]
    public async Task ForwardedForIsBelievedOnlyFromATrustedProxy(string peer, string forwarded, string expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var app = new ApplicationBuilder(services.BuildServiceProvider());
        app.UseLariClientOrigin(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lari:Network:TrustedProxies"] = "10.42.0.0/16",
                ["Lari:Network:UntrustedProxies"] = "10.42.0.1"
            })
            .Build());
        string? seen = null;
        string? audited = null;
        app.Run(context =>
        {
            var remote = context.Connection.RemoteIpAddress;
            seen = (remote is { IsIPv4MappedToIPv6: true } ? remote.MapToIPv4() : remote)?.ToString();
            audited = SecurityAuditOrigin.Current?.SourceIp;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Headers["X-Forwarded-For"] = forwarded;

        await app.Build()(context);

        Assert.Equal(expected, seen);
        Assert.Equal(expected, audited);
    }
}
