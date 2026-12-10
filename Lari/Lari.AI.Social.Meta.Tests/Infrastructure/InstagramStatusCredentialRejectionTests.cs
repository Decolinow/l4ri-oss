using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Infrastructure;

/// <summary>A refused status credential says nothing about the media, so the status stays unknown.</summary>
public sealed class InstagramStatusCredentialRejectionTests
{
    private static InstagramPublishingStatusAdapter Adapter(HttpStatusCode status, string body = "")
        => new(
            new HttpClient(new FakeHttpMessageHandler(_ => HttpResponses.Json(status, body))) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new InstagramOptions { AccessToken = "token" }));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    public async Task Http401And403_AreUnknownWithTheStatusAsCode(HttpStatusCode status, string code)
    {
        var snapshot = await Adapter(status).GetStatusAsync(new PublishingStatusRequest("instagram", "17900000000000001"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal(code, snapshot.ErrorCode);
    }

    [Fact]
    public async Task OtherStatesKeepTheirMapping()
    {
        var token = TestContext.Current.CancellationToken;
        var request = new PublishingStatusRequest("instagram", "17900000000000001");

        Assert.Equal(PublishingRemoteStatus.NotFound, (await Adapter(HttpStatusCode.NotFound).GetStatusAsync(request, token)).Status);
        Assert.Equal(PublishingRemoteStatus.Published, (await Adapter(HttpStatusCode.OK, """{"status_code":"FINISHED"}""").GetStatusAsync(request, token)).Status);
        Assert.Equal(PublishingRemoteStatus.Failed, (await Adapter(HttpStatusCode.OK, """{"status_code":"ERROR"}""").GetStatusAsync(request, token)).Status);
    }
}
