using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.X.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.X.Tests;

/// <summary>A refused status credential says nothing about the post, so the status stays unknown.</summary>
public sealed class XStatusCredentialRejectionTests
{
    private static XPublishingStatusAdapter Adapter(HttpStatusCode status)
        => new(
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(status))) { BaseAddress = new Uri("https://api.x.com") },
            Options.Create(new XOptions { BearerToken = "token" }));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    public async Task Http401And403_AreUnknownWithTheStatusAsCode(HttpStatusCode status, string code)
    {
        var snapshot = await Adapter(status).GetStatusAsync(new PublishingStatusRequest("x", "1234567890"), TestContext.Current.CancellationToken);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal(code, snapshot.ErrorCode);
    }

    [Fact]
    public async Task Http404_IsStillNotFoundAndHttp200StillPublished()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.Equal(PublishingRemoteStatus.NotFound, (await Adapter(HttpStatusCode.NotFound).GetStatusAsync(new PublishingStatusRequest("x", "1"), token)).Status);
        Assert.Equal(PublishingRemoteStatus.Published, (await Adapter(HttpStatusCode.OK).GetStatusAsync(new PublishingStatusRequest("x", "1"), token)).Status);
    }
}
