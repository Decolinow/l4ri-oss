using Lari.AI.Core.UserMedia.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.UserMedia;

/// <summary>Each image entry says which image it is, so a model cannot pair an id with the wrong picture.</summary>
public sealed class MediaReferenceBlockOrdinalTests
{
    private static MediaReference Image(string id) => new(id, MediaReference.ImageKind, "image/png", 3, 1, 1, new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void TwoImagesAreNumberedInRequestOrderWithTheirIds()
    {
        var text = MediaReferenceBlock.Format([Image("id-b"), Image("id-a")]);

        var first = text.IndexOf("Image 1 of 2 (MediaId id-b)", StringComparison.Ordinal);
        var second = text.IndexOf("Image 2 of 2 (MediaId id-a)", StringComparison.Ordinal);
        Assert.True(first >= 0 && second > first);
        Assert.Contains("the MediaId under Image N belongs to Image N", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ASingleImageKeepsItsEntryAndGainsOnlyTheOrdinal()
    {
        var text = MediaReferenceBlock.Format([Image("id-1")]);

        Assert.Contains("Image 1 of 1 (MediaId id-1)\nMediaId: id-1", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextIsTheSameForTheSameReferences()
        => Assert.Equal(MediaReferenceBlock.Format([Image("a"), Image("b")]), MediaReferenceBlock.Format([Image("a"), Image("b")]));
}
