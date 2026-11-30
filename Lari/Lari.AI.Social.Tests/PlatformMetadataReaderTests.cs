using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Xunit;

namespace Lari.AI.Social.Tests;

public sealed class PlatformMetadataReaderTests
{
    private static Dictionary<string, string> Metadata(params (string Key, string Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value);

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" True ", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public void GetBool_ParsesTrueAndFalseIgnoringCase(string raw, bool expected)
    {
        var metadata = Metadata(("k", raw));

        Assert.Equal(expected, PlatformMetadataReader.GetBool(metadata, "k"));
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("")]
    public void GetBool_ForAMissingOrMalformedValue_ReturnsNull(string raw)
    {
        Assert.Null(PlatformMetadataReader.GetBool(Metadata(("k", raw)), "k"));
        Assert.Null(PlatformMetadataReader.GetBool(Metadata(), "k"));
        Assert.Null(PlatformMetadataReader.GetBool(null, "k"));
    }

    [Fact]
    public void GetInt_ParsesInvariantIntegers()
    {
        Assert.Equal(1500, PlatformMetadataReader.GetInt(Metadata(("k", "1500")), "k"));
        Assert.Equal(-3, PlatformMetadataReader.GetInt(Metadata(("k", " -3 ")), "k"));
        Assert.Null(PlatformMetadataReader.GetInt(Metadata(("k", "1,500")), "k"));
        Assert.Null(PlatformMetadataReader.GetInt(Metadata(("k", "1.5")), "k"));
        Assert.Null(PlatformMetadataReader.GetInt(Metadata(), "k"));
    }

    [Fact]
    public void GetList_SplitsOnCommaAndTrims()
    {
        var list = PlatformMetadataReader.GetList(Metadata(("k", " a , b,,c ")), "k");

        Assert.Equal(["a", "b", "c"], list);
        Assert.Empty(PlatformMetadataReader.GetList(Metadata(), "k"));
        Assert.Empty(PlatformMetadataReader.GetList(null, "k"));
    }

    [Fact]
    public void GetString_TrimsAndTreatsBlankAsMissing()
    {
        Assert.Equal("v", PlatformMetadataReader.GetString(Metadata(("k", " v ")), "k"));
        Assert.Null(PlatformMetadataReader.GetString(Metadata(("k", "  ")), "k"));
        Assert.Null(PlatformMetadataReader.GetString(Metadata(), "k"));
    }

    [Fact]
    public void GetInstant_ParsesIso8601AndRejectsGarbage()
    {
        var instant = PlatformMetadataReader.GetInstant(Metadata(("k", "2026-11-16T10:30:00Z")), "k");

        Assert.Equal(new DateTimeOffset(2026, 11, 16, 10, 30, 0, TimeSpan.Zero), instant);
        Assert.Null(PlatformMetadataReader.GetInstant(Metadata(("k", "tomorrow")), "k"));
        Assert.Null(PlatformMetadataReader.GetInstant(Metadata(), "k"));
    }

    [Fact]
    public void UnknownKeysAreIgnored()
    {
        var metadata = Metadata(("x.future", "1"), (PlatformMetadataKeys.TikTok.PrivacyLevel, "SELF_ONLY"));

        var value = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.TikTok.PrivacyLevel);

        Assert.Equal("SELF_ONLY", value);
    }

    [Fact]
    public void AccountMetadataKeepsItsWireNames()
    {
        Assert.Equal("socialAccountId", PlatformMetadataKeys.AccountId);
        Assert.Equal("channelAccountId", PlatformMetadataKeys.LegacyAccountId);
        Assert.Equal("externalAccountId", PlatformMetadataKeys.ExternalAccountId);
    }

    [Fact]
    public void GetAccountId_ReadsTheNewName()
    {
        var metadata = Metadata(("socialAccountId", " acc-new "));

        Assert.Equal("acc-new", PlatformMetadataReader.GetAccountId(metadata));
    }

    [Fact]
    public void GetAccountId_FallsBackToTheLegacyName()
    {
        var metadata = Metadata(("channelAccountId", " acc-old "));

        Assert.Equal("acc-old", PlatformMetadataReader.GetAccountId(metadata));
    }

    [Fact]
    public void GetAccountId_PrefersTheNewNameWhenBothArePresent()
    {
        var metadata = Metadata(("channelAccountId", "acc-old"), ("socialAccountId", "acc-new"));

        Assert.Equal("acc-new", PlatformMetadataReader.GetAccountId(metadata));
    }

    [Fact]
    public void GetAccountId_TreatsABlankNewNameAsAbsent()
    {
        var metadata = Metadata(("socialAccountId", "  "), ("channelAccountId", "acc-old"));

        Assert.Equal("acc-old", PlatformMetadataReader.GetAccountId(metadata));
    }

    [Fact]
    public void GetAccountId_IsNullWithoutEitherName()
    {
        Assert.Null(PlatformMetadataReader.GetAccountId(Metadata(("x", "1"))));
        Assert.Null(PlatformMetadataReader.GetAccountId(null));
        Assert.Null(PlatformMetadataReader.GetAccountId(Metadata(("channelAccountId", " "))));
    }

    [Theory]
    [InlineData("socialAccountId", true)]
    [InlineData("channelAccountId", true)]
    [InlineData("externalAccountId", false)]
    public void HasAccountKey_IsTrueForEitherName_EvenWhenBlank(string key, bool expected)
    {
        Assert.Equal(expected, PlatformMetadataReader.HasAccountKey(Metadata((key, ""))));
        Assert.False(PlatformMetadataReader.HasAccountKey(null));
    }
}
