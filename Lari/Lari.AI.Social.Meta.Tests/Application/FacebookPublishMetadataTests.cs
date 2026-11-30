using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

public sealed class FacebookPublishMetadataTests
{
    private static Dictionary<string, string> Metadata(params (string Key, string Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public void FacebookPublishMetadata_ReadsTheTypedValues()
    {
        var read = FacebookPublishMetadata.Read(Metadata(
            (PlatformMetadataKeys.Facebook.Format, " Reel "),
            (PlatformMetadataKeys.Facebook.PublishMode, "unpublished"),
            (PlatformMetadataKeys.Facebook.IsAiGenerated, "true"),
            (PlatformMetadataKeys.Facebook.Title, " My title ")));

        Assert.Equal("reel", read.Format);
        Assert.True(read.Unpublished);
        Assert.True(read.IsAiGenerated);
        Assert.Equal("My title", read.Title);
        Assert.Null(read.Link);
    }

    [Fact]
    public void FacebookPublishMetadata_DefaultsToPublishedWithNoFormat()
    {
        var read = FacebookPublishMetadata.Read(null);

        Assert.Null(read.Format);
        Assert.False(read.Unpublished);
        Assert.Null(read.IsAiGenerated);
    }

    [Fact]
    public void FacebookPublishMetadata_ReadsAnInvalidFormatAsAbsent()
    {
        Assert.Null(FacebookPublishMetadata.Read(Metadata((PlatformMetadataKeys.Facebook.Format, "story"))).Format);
    }
}
