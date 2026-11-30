using System.Net;
using System.Text;
using Lari.AI.Core.Shared.Http;
using Xunit;

namespace Lari.AI.Core.Tests.Shared.Http;

public class OutboundHttpTests
{
    [Fact]
    public void Redact_RemovesExplicitSecretsTokenFieldsAndAuthSchemes()
    {
        var text = "secret-value access_token=abc123 {\"refresh_token\":\"r-1\"} Bearer xyz OAuth qrs";

        var redacted = OutboundHttp.Redact(text, "secret-value");

        Assert.DoesNotContain("secret-value", redacted);
        Assert.DoesNotContain("abc123", redacted);
        Assert.DoesNotContain("r-1", redacted);
        Assert.DoesNotContain("xyz", redacted);
        Assert.DoesNotContain("qrs", redacted);
        Assert.Contains("[redacted]", redacted);
    }

    [Fact]
    public void SafeText_TruncatesAfterRedaction()
    {
        var text = new string('a', OutboundHttp.MaxFailureTextLength + 50);

        Assert.Equal(OutboundHttp.MaxFailureTextLength, OutboundHttp.SafeText(text).Length);
    }

    [Fact]
    public void CreateNoRedirectHandler_DoesNotFollowRedirects()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(OutboundHttp.CreateNoRedirectHandler());

        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task SendAsync_ReturnsBodyWithinTheBound()
    {
        using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(Respond("ok"))));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/");

        var response = await OutboundHttp.SendAsync(client, request, 5, CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("ok", response.Body);
    }

    [Fact]
    public async Task SendAsync_ThrowsTooLarge_WhenBodyExceedsTheBound()
    {
        var body = new string('x', OutboundHttp.MaxResponseBytes + 1);
        using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body))),
        })));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/");

        await Assert.ThrowsAsync<OutboundHttpResponseTooLargeException>(
            () => OutboundHttp.SendAsync(client, request, 5, CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_ThrowsTimeout_WhenTheDeadlinePasses_ButCallerCancellationStaysCancellation()
    {
        using var client = new HttpClient(new StubHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Respond("never");
        }));

        using (var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/"))
        {
            await Assert.ThrowsAsync<OutboundHttpTimeoutException>(
                () => OutboundHttp.SendAsync(client, request, 1, CancellationToken.None));
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var second = new HttpRequestMessage(HttpMethod.Get, "https://example.test/");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OutboundHttp.SendAsync(client, second, 30, cancelled.Token));
    }

    private static HttpResponseMessage Respond(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
