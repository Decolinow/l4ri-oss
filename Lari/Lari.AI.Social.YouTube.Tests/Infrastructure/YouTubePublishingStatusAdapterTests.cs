using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

public sealed class YouTubePublishingStatusAdapterTests
{
    private static YouTubePublishingStatusAdapter CreateAdapter(string uploadStatus)
        => new(
            new HttpClient(new FakeHttpMessageHandler(_ => HttpResponses.Json(
                HttpStatusCode.OK,
                $$$"""{"items":[{"status":{"uploadStatus":"{{{uploadStatus}}}"}}]}"""))) { BaseAddress = new Uri("https://www.googleapis.com") },
            Options.Create(new YouTubeOptions { AccessToken = "token" }));

    [Fact]
    public async Task ProcessedVideo_IsPublishedAndCarriesTheWatchUrlBuiltFromTheVideoId()
    {
        var snapshot = await CreateAdapter("processed").GetStatusAsync(
            new PublishingStatusRequest("youtube", "dQw4w9WgXcQ"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", snapshot.PermalinkUrl);
    }

    [Fact]
    public async Task UploadedVideo_IsStillProcessingAndHasNoPermalink()
    {
        var snapshot = await CreateAdapter("uploaded").GetStatusAsync(
            new PublishingStatusRequest("youtube", "dQw4w9WgXcQ"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
        Assert.Null(snapshot.PermalinkUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RejectedCredential_IsUnknown(HttpStatusCode status)
    {
        var adapter = new YouTubePublishingStatusAdapter(
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(status))) { BaseAddress = new Uri("https://www.googleapis.com") },
            Options.Create(new YouTubeOptions { AccessToken = "token" }));

        var snapshot = await adapter.GetStatusAsync(
            new PublishingStatusRequest("youtube", "dQw4w9WgXcQ"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal(((int)status).ToString(), snapshot.ErrorCode);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("rejected")]
    [InlineData("deleted")]
    public async Task VideoThatIsNotLive_HasNoPermalink(string uploadStatus)
    {
        var snapshot = await CreateAdapter(uploadStatus).GetStatusAsync(
            new PublishingStatusRequest("youtube", "dQw4w9WgXcQ"), TestContext.Current.CancellationToken);

        Assert.Null(snapshot.PermalinkUrl);
    }
}
