using System.Net;
using Lari.AI.Core.Generation.Download;
using Xunit;

namespace Lari.AI.Core.Tests.Providers;

public sealed class ResponseUrlHandlerTests
{
    [Theory]
    [InlineData("http://api.internal:9/", false)]
    [InlineData("http://api.internal:10/", true)]
    [InlineData("http://elsewhere.internal:9/", true)]
    public async Task OnlyTheConfiguredOrigin_MayResolveToAPrivateAddress(string url, bool refused)
    {
        using var client = new HttpClient(SafeMediaHttpHandler.Create(
            resolver: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]),
            trustedOrigins: [new Uri("http://api.internal:9/")]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Nothing listens on these ports, so an accepted destination fails later, on the connection itself.
        var error = await Record.ExceptionAsync(() => client.GetAsync(url, timeout.Token));

        Assert.NotNull(error);
        Assert.Equal(refused, error.ToString().Contains("not allowed", StringComparison.Ordinal));
    }
}
