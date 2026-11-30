using Lari.AI.Social.Domain;
using Lari.AI.Social.TikTok.Application;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Application;

public sealed class TikTokAssetSpecTests
{
    [Fact]
    public void Validate_WithExactlyOneMediaAndShortCaption_ReturnsNull()
    {
        var content = new PublishableContent("tiktok", "A short caption", ["video-1"]);

        Assert.Null(TikTokAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithNoMedia_ReturnsError()
    {
        var content = new PublishableContent("tiktok", "Caption", []);

        Assert.Contains("none was provided", TikTokAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithMultipleMedia_ReturnsError()
    {
        var content = new PublishableContent("tiktok", "Caption", ["video-1", "video-2"]);

        Assert.Contains("2 were provided", TikTokAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithCaptionOverLimit_ReturnsError()
    {
        var content = new PublishableContent("tiktok", new string('a', TikTokAssetSpec.MaxCaptionLength + 1), ["video-1"]);

        Assert.Contains("TikTok allows at most", TikTokAssetSpec.Validate(content));
    }

    [Theory]
    [InlineData("video/mp4", true)]
    [InlineData("video/quicktime", true)]
    [InlineData("image/png", false)]
    [InlineData("application/pdf", false)]
    public void ValidateContentType_OnlyAcceptsVideoTypes(string contentType, bool expectedValid)
    {
        var error = TikTokAssetSpec.ValidateContentType(contentType);

        Assert.Equal(expectedValid, error is null);
    }
}
