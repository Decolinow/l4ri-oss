using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Infrastructure;

public sealed class PublishingStatusPermalinkTests
{
    private static HttpClient Client(FakeHttpMessageHandler handler)
        => new(handler) { BaseAddress = new Uri("https://graph.facebook.com") };

    [Fact]
    public async Task Instagram_ReturnsThePermalinkOfTheMedia_AndAsksForIt()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK,
            """{"id":"17900000000000001","status_code":"FINISHED","permalink":"https://www.instagram.com/p/Abc123/"}"""));
        var adapter = new InstagramPublishingStatusAdapter(
            Client(handler), Options.Create(new InstagramOptions { AccessToken = "token" }));

        var snapshot = await adapter.GetStatusAsync(
            new PublishingStatusRequest("instagram", "17900000000000001"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
        Assert.Equal("https://www.instagram.com/p/Abc123/", snapshot.PermalinkUrl);
        Assert.Contains("permalink", handler.Requests[0].Uri!.Query);
    }

    [Fact]
    public async Task Instagram_WithoutAPermalinkInTheResponse_LeavesItNull()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, """{"id":"17900000000000001","status_code":"FINISHED"}"""));
        var adapter = new InstagramPublishingStatusAdapter(
            Client(handler), Options.Create(new InstagramOptions { AccessToken = "token" }));

        var snapshot = await adapter.GetStatusAsync(
            new PublishingStatusRequest("instagram", "17900000000000001"), TestContext.Current.CancellationToken);

        Assert.Null(snapshot.PermalinkUrl);
    }

    [Fact]
    public async Task Facebook_ReturnsThePermalinkUrlOfThePost_AndAsksForIt()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK,
            """{"id":"page_1","is_published":true,"permalink_url":"https://www.facebook.com/page/posts/1"}"""));
        var adapter = new MetaPublishingStatusAdapter(
            Client(handler), Options.Create(new MetaOptions { AccessToken = "token" }));

        var snapshot = await adapter.GetStatusAsync(
            new PublishingStatusRequest("facebook", "page_1"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
        Assert.Equal("https://www.facebook.com/page/posts/1", snapshot.PermalinkUrl);
        Assert.Contains("permalink_url", handler.Requests[0].Uri!.Query);
    }

    [Fact]
    public async Task Facebook_WithoutAPermalinkInTheResponse_LeavesItNull()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, """{"id":"page_1","is_published":true}"""));
        var adapter = new MetaPublishingStatusAdapter(
            Client(handler), Options.Create(new MetaOptions { AccessToken = "token" }));

        var snapshot = await adapter.GetStatusAsync(
            new PublishingStatusRequest("facebook", "page_1"), TestContext.Current.CancellationToken);

        Assert.Null(snapshot.PermalinkUrl);
    }
}
