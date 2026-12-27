using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

public sealed class InstagramAssetSpecTests
{
    [Fact]
    public void Validate_WithExactlyOneMediaAndShortCaption_ReturnsNull()
    {
        var content = new PublishableContent("instagram", "A short caption", ["asset-1"]);

        Assert.Null(InstagramAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithNoMedia_ReturnsError()
    {
        var content = new PublishableContent("instagram", "Caption", []);

        Assert.Contains("none was provided", InstagramAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithCarouselMedia_ReturnsNull()
    {
        var content = new PublishableContent("instagram", "Caption", ["asset-1", "asset-2"]);

        Assert.Null(InstagramAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithMoreThanTwentyMedia_ReturnsError()
    {
        var content = new PublishableContent("instagram", "Caption", Enumerable.Range(1, 21).Select(index => $"asset-{index}").ToArray());

        Assert.Contains("at most 20", InstagramAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithCaptionOverLimit_ReturnsError()
    {
        var content = new PublishableContent("instagram", new string('a', InstagramAssetSpec.MaxCaptionLength + 1), ["asset-1"]);

        Assert.Contains("Instagram allows at most", InstagramAssetSpec.Validate(content));
    }

    [Theory]
    [InlineData("image/jpeg", false)]
    [InlineData("image/png", false)]
    [InlineData("video/mp4", true)]
    public void ClassifyContentType_RecognizesImageAndVideo(string contentType, bool expectedIsVideo)
    {
        Assert.Equal(expectedIsVideo, InstagramAssetSpec.ClassifyContentType(contentType));
    }

    [Fact]
    public void ClassifyContentType_ForUnsupportedType_ReturnsNull()
    {
        Assert.Null(InstagramAssetSpec.ClassifyContentType("application/pdf"));
    }

    [Fact]
    public void IsSupportedImageContentType_OnlyAcceptsJpeg()
    {
        Assert.True(InstagramAssetSpec.IsSupportedImageContentType("image/jpeg"));
        Assert.False(InstagramAssetSpec.IsSupportedImageContentType("image/png"));
    }
}
