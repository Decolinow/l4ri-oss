using System.Net;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Xunit;

namespace Lari.AI.Providers.Pollinations.Tests;

/// <summary>A client built without an HttpClient must not follow a redirect with the bearer key attached.</summary>
public sealed class PollinationsFallbackClientTests
{
    [Fact]
    public async Task TheFallbackClient_DoesNotFollowARedirect()
    {
        using var other = new HttpListener();
        var otherPort = FreePort();
        other.Prefixes.Add($"http://127.0.0.1:{otherPort}/");
        other.Start();
        var otherHit = false;
        var otherTask = Task.Run(async () =>
        {
            try
            {
                var context = await other.GetContextAsync();
                otherHit = true;
                context.Response.Close();
            }
            catch (Exception)
            {
                // Listener stopped before any request arrived: the expected outcome.
            }
        }, TestContext.Current.CancellationToken);

        using var first = new HttpListener();
        var firstPort = FreePort();
        first.Prefixes.Add($"http://127.0.0.1:{firstPort}/");
        first.Start();
        var firstTask = Task.Run(async () =>
        {
            var context = await first.GetContextAsync();
            context.Response.StatusCode = 307;
            context.Response.RedirectLocation = $"http://127.0.0.1:{otherPort}/v1/chat/completions";
            context.Response.Close();
        }, TestContext.Current.CancellationToken);

        using var client = new PollinationsChatClient(new PollinationsOptions { ApiKey = "secret", BaseUrl = $"http://127.0.0.1:{firstPort}" });

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(
            [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")],
            cancellationToken: TestContext.Current.CancellationToken));
        await firstTask;
        other.Stop();
        await otherTask;

        Assert.False(otherHit, "the redirect target must never be contacted");
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
