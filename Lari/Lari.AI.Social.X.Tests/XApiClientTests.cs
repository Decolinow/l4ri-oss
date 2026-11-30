using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.X.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.X.Tests;

public sealed class XApiClientTests
{
    private sealed class Handler(HttpStatusCode status, string response) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response) };
        }
    }

    [Fact]
    public async Task PublishAsync_PostsTweetAndReturnsId()
    {
        var handler = new Handler(HttpStatusCode.Created, "{\"data\":{\"id\":\"1234567890123456789\"}}");
        var client = new XApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.x.com") },
            Options.Create(new XOptions { BearerToken = "token" }));

        var result = await client.PublishAsync(new PublishableContent("x", "hello", []), "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("1234567890123456789", result.ExternalPostId);
        Assert.Equal("/2/tweets", handler.Request!.RequestUri!.AbsolutePath);
        Assert.Contains("hello", handler.Body);
    }

    [Fact]
    public async Task PublishAsync_RejectsMediaStorageKeys()
    {
        var handler = new Handler(HttpStatusCode.OK, "{}");
        var client = new XApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.x.com") },
            Options.Create(new XOptions { BearerToken = "token" }));

        var result = await client.PublishAsync(new PublishableContent("x", "hello", ["content/a"]), "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("media_not_supported", result.ErrorCode);
        Assert.Null(handler.Request);
    }
}
