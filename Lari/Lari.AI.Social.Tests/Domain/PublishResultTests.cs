using Lari.AI.Social.Domain;
using Xunit;

namespace Lari.AI.Social.Tests.Domain;

public sealed class PublishResultTests
{
    [Fact]
    public void Success_CarriesExternalPostId()
    {
        var result = PublishResult.Success("ig-post-1");

        Assert.True(result.IsSuccess);
        Assert.Equal("ig-post-1", result.ExternalPostId);
    }

    [Fact]
    public void Failure_CarriesErrorCodeAndDescription()
    {
        var result = PublishResult.Failure("rate_limited", "Too many requests");

        Assert.False(result.IsSuccess);
        Assert.Equal("rate_limited", result.ErrorCode);
        Assert.Equal("Too many requests", result.ErrorDescription);
    }
}
