using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

/// <summary>A refused status credential says nothing about the post, so the status stays unknown.</summary>
public sealed class LinkedInStatusCredentialRejectionTests
{
    private const string Urn = "urn:li:share:123";

    private static LinkedInPublishingStatusAdapter Adapter(HttpStatusCode status)
        => new(
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(status))) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "token" }));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    public async Task Http401And403_AreUnknownWithTheStatusAsCode(HttpStatusCode status, string code)
    {
        var snapshot = await Adapter(status).GetStatusAsync(new PublishingStatusRequest("linkedin", Urn), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal(code, snapshot.ErrorCode);
    }

    [Fact]
    public async Task Http404_IsStillNotFoundAndHttp200StillPublished()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.Equal(PublishingRemoteStatus.NotFound, (await Adapter(HttpStatusCode.NotFound).GetStatusAsync(new PublishingStatusRequest("linkedin", Urn), token)).Status);
        Assert.Equal(PublishingRemoteStatus.Published, (await Adapter(HttpStatusCode.OK).GetStatusAsync(new PublishingStatusRequest("linkedin", Urn), token)).Status);
    }
}
