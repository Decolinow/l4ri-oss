using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

public sealed class FacebookMetadataValidatorTests
{
    private static readonly PlatformMetadataValidatorRegistry Registry = new([FacebookMetadataValidator.Instance]);

    private static Dictionary<string, string> Metadata(params (string Key, string Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public void Facebook_WithNoMetadata_IsValid()
    {
        Assert.True(Registry.Validate("facebook", null).IsValid);
        Assert.True(Registry.Validate("facebook", Metadata()).IsValid);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("photo")]
    [InlineData("reel")]
    [InlineData("REEL")]
    [InlineData("video")]
    [InlineData(" Photo ")]
    public void Facebook_WithAKnownFormat_IsValid(string format)
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.Format, format)));

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("story")]
    [InlineData("clip")]
    [InlineData("")]
    [InlineData("   ")]
    public void Facebook_WithAnUnknownOrBlankFormat_ReportsInvalidFormat(string format)
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.Format, format)));

        var issue = Assert.Single(result.Issues);
        Assert.Equal(PlatformMetadataKeys.Facebook.Format, issue.Key);
        Assert.Equal(FacebookMetadataErrorCodes.InvalidFacebookFormat, issue.Code);
    }

    [Fact]
    public void Facebook_ChannelNameIsComparedIgnoringCase()
    {
        var result = Registry.Validate(
            "Facebook", Metadata((PlatformMetadataKeys.Facebook.Format, "story")));

        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("published", true)]
    [InlineData("unpublished", true)]
    [InlineData("UNPUBLISHED", true)]
    [InlineData("draft", false)]
    [InlineData("", false)]
    public void Facebook_PublishMode_AcceptsOnlyTheTwoModes(string mode, bool valid)
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.PublishMode, mode)));

        Assert.Equal(valid, result.IsValid);
        if (!valid)
        {
            Assert.Equal(FacebookMetadataErrorCodes.InvalidFacebookPublishMode, result.First!.Code);
        }
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("")]
    public void Facebook_IsAiGenerated_MustBeABoolean(string value)
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.IsAiGenerated, value)));

        Assert.Equal(FacebookMetadataErrorCodes.InvalidFacebookIsAiGenerated, result.First!.Code);
    }

    [Fact]
    public void Facebook_IsAiGenerated_AcceptsTrueAndFalse()
    {
        Assert.True(Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.IsAiGenerated, "true"))).IsValid);
        Assert.True(Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.IsAiGenerated, "False"))).IsValid);
    }

    [Theory]
    [InlineData("ftp://example.com/a")]
    [InlineData("example.com/a")]
    [InlineData("/relative")]
    [InlineData("javascript:alert(1)")]
    public void Facebook_Link_MustBeAnAbsoluteHttpUrl(string link)
    {
        var result = Registry.Validate(
            "facebook",
            Metadata((PlatformMetadataKeys.Facebook.Format, "link"), (PlatformMetadataKeys.Facebook.Link, link)));

        Assert.Equal(FacebookMetadataErrorCodes.InvalidFacebookLink, Assert.Single(result.Issues).Code);
    }

    [Fact]
    public void Facebook_LinkFormat_RequiresALink()
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.Format, "link")));

        Assert.Equal(FacebookMetadataErrorCodes.FacebookLinkRequired, Assert.Single(result.Issues).Code);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("photo")]
    [InlineData("reel")]
    public void Facebook_Link_IsNotAcceptedWithAFormatThatDoesNotCarryOne(string format)
    {
        var result = Registry.Validate(
            "facebook",
            Metadata((PlatformMetadataKeys.Facebook.Format, format), (PlatformMetadataKeys.Facebook.Link, "https://example.com/a")));

        Assert.Equal(FacebookMetadataErrorCodes.FacebookLinkNotAllowed, Assert.Single(result.Issues).Code);
    }

    [Fact]
    public void Facebook_LinkWithoutAFormat_IsValid()
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.Link, "https://example.com/a")));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Facebook_BrandedSponsorId_AcceptsDigits_AndRejectsEverythingElse()
    {
        Assert.True(Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.BrandedSponsorId, "123456789012345"))).IsValid);

        foreach (var bad in new[] { "anything", "12 34", "12a", "  ", new string('1', 33) })
        {
            var result = Registry.Validate(
                "facebook", Metadata((PlatformMetadataKeys.Facebook.BrandedSponsorId, bad)));

            Assert.Equal(FacebookMetadataErrorCodes.InvalidFacebookBrandedSponsorId, result.First!.Code);
        }
    }

    [Fact]
    public void Facebook_ScheduledPublishAt_MustBeAnIso8601Instant()
    {
        var result = Registry.Validate(
            "facebook", Metadata((PlatformMetadataKeys.Facebook.ScheduledPublishAt, "not a date")));

        Assert.Equal(FacebookMetadataErrorCodes.InvalidFacebookScheduledPublishAt, result.First!.Code);
    }

    [Theory]
    [InlineData("instagram")]
    [InlineData("tiktok")]
    [InlineData("youtube")]
    [InlineData("linkedin")]
    public void OtherChannels_AreNotCheckedAgainstFacebookKeys(string channel)
    {
        var result = Registry.Validate(
            channel, Metadata((PlatformMetadataKeys.Facebook.Format, "story")));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Facebook_KeysOfOtherChannels_AreIgnored()
    {
        var result = Registry.Validate(
            "facebook",
            Metadata(
                (PlatformMetadataKeys.Instagram.ShareToFeed, "maybe"),
                (PlatformMetadataKeys.TikTok.PrivacyLevel, ""),
                (PlatformMetadataKeys.YouTube.MadeForKids, "nope")));

        Assert.True(result.IsValid);
    }
}
