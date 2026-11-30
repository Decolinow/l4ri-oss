using Lari.AI.Social.Domain;
using Xunit;

namespace Lari.AI.Social.Tests.Domain;

public class NetworkContractsTests
{
    [Fact]
    public void PublishableContent_CarriesTheNetwork()
    {
        var content = new PublishableContent("facebook", "caption", []);

        Assert.Equal("facebook", content.Network);
        Assert.Equal("tiktok", (content with { Network = "tiktok" }).Network);
    }

    [Fact]
    public void PublishingStatusRequest_CarriesTheNetwork()
    {
        var request = new PublishingStatusRequest("youtube", "post-1");

        Assert.Equal("youtube", request.Network);
        Assert.Equal("x", (request with { Network = "x" }).Network);
    }

    [Fact]
    public void SocialAccountReference_CarriesTheNetwork()
    {
        var account = new SocialAccountReference("acc-1", "linkedin", "urn:li:organization:1", true);

        Assert.Equal("linkedin", account.Network);
    }

    [Fact]
    public void AccountIdKey_IsSocialAccountId_AndTheOldNameStaysAsALegacyAlias()
    {
        Assert.Equal("socialAccountId", PlatformMetadataKeys.AccountId);
        Assert.Equal("channelAccountId", PlatformMetadataKeys.LegacyAccountId);
    }
}
