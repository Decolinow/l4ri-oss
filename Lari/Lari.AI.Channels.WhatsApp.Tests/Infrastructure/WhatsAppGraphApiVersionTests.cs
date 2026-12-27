using System.Net;
using System.Text;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

/// <summary>The configured Graph API version is placed in the request path, so it is validated before any request.</summary>
public sealed class WhatsAppGraphApiVersionTests
{
    private static (WhatsAppCloudApiClient Client, List<HttpRequestMessage> Requests) CreateClient(string? graphApiVersion)
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new RecordingHandler(request =>
        {
            requests.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messaging_product":"whatsapp","messages":[{"id":"wamid.out"}],"url":"https://example.test/m","mime_type":"image/png","id":"m"}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var options = new WhatsAppOptions
        {
            GraphApiVersion = graphApiVersion!,
            PhoneNumberId = "1234",
            AccessToken = "token-123",
        };
        var client = new WhatsAppCloudApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com/") }, Options.Create(options));
        return (client, requests);
    }

    [Theory]
    [InlineData("v23.0", "v23.0")]
    [InlineData("23.0", "v23.0")]
    [InlineData("V24.1", "v24.1")]
    [InlineData(" v23.0 ", "v23.0")]
    public async Task AValidVersion_IsNormalizedIntoTheRequestPath(string configured, string expectedSegment)
    {
        var (client, requests) = CreateClient(configured);

        await client.SendTextAsync("15551234567", "Hello", null, CancellationToken.None);
        await client.ResolveMediaAsync("media-1", CancellationToken.None);

        Assert.Equal(2, requests.Count);
        Assert.Equal($"https://graph.facebook.com/{expectedSegment}/1234/messages", requests[0].RequestUri!.ToString());
        Assert.Equal($"https://graph.facebook.com/{expectedSegment}/media-1?phone_number_id=1234", requests[1].RequestUri!.ToString());
    }

    [Theory]
    [InlineData("v23.0/../x")]
    [InlineData("v23.0?x=1")]
    [InlineData("v23.0#frag")]
    [InlineData("23")]
    [InlineData("v23")]
    [InlineData("../23.0")]
    [InlineData("v23.0/")]
    [InlineData("v1234.0")]
    [InlineData("v23.123")]
    [InlineData("vv23.0")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task AnInvalidVersion_IsRejectedBeforeAnyRequestIsSent(string? configured)
    {
        var (client, requests) = CreateClient(configured);

        var send = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SendTextAsync("15551234567", "Hello", null, CancellationToken.None));
        var media = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ResolveMediaAsync("media-1", CancellationToken.None));

        Assert.Empty(requests);
        Assert.DoesNotContain("token-123", send.Message);
        Assert.DoesNotContain("token-123", media.Message);
        Assert.Contains("GraphApiVersion", send.Message);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
