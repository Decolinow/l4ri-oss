using Lari.AI.Social.Domain;
using Lari.AI.Social.YouTube.Application;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Application;

public sealed class YouTubeAssetSpecTests
{
    [Fact]
    public void Validate_WithExactlyOneMediaAndShortDescription_ReturnsNull()
    {
        var content = new PublishableContent("youtube", "A short description", ["video-1"]);

        Assert.Null(YouTubeAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithNoMedia_ReturnsError()
    {
        var content = new PublishableContent("youtube", "Description", []);

        Assert.Contains("none was provided", YouTubeAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithMultipleMedia_ReturnsError()
    {
        var content = new PublishableContent("youtube", "Description", ["video-1", "video-2"]);

        Assert.Contains("2 were provided", YouTubeAssetSpec.Validate(content));
    }

    [Fact]
    public void Validate_WithDescriptionOverLimit_ReturnsError()
    {
        var content = new PublishableContent("youtube", new string('a', YouTubeAssetSpec.MaxDescriptionLength + 1), ["video-1"]);

        Assert.Contains("YouTube allows at most", YouTubeAssetSpec.Validate(content));
    }

    [Theory]
    [InlineData("video/mp4", true)]
    [InlineData("video/quicktime", true)]
    [InlineData("image/png", false)]
    public void ValidateContentType_OnlyAcceptsVideoTypes(string contentType, bool expectedValid)
    {
        var error = YouTubeAssetSpec.ValidateContentType(contentType);

        Assert.Equal(expectedValid, error is null);
    }

    [Fact]
    public void DeriveTitle_UsesFirstLineOfCaption()
    {
        var title = YouTubeAssetSpec.DeriveTitle("Hook line here\nRest of the description goes on and on.");

        Assert.Equal("Hook line here", title);
    }

    [Fact]
    public void DeriveTitle_TruncatesLongFirstLineToMaxLength()
    {
        var longLine = new string('a', YouTubeAssetSpec.MaxTitleLength + 50);

        var title = YouTubeAssetSpec.DeriveTitle(longLine);

        Assert.Equal(YouTubeAssetSpec.MaxTitleLength, title.Length);
    }
}
