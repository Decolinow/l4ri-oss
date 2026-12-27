using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Identity;

public sealed class UserPreferencesPolicyTests
{
    [Fact]
    public void Validate_AcceptsEveryWhitelistedKeyWithItsDefaultValue()
    {
        var document = new Dictionary<string, string?>
        {
            ["theme"] = "system",
            ["language"] = "pt-BR",
            ["density"] = "default",
            ["chatDisplayMode"] = "default",
            ["messageTextSize"] = "default",
            ["motion"] = "system",
            ["sendMode"] = "enter",
            ["locale"] = "tenant",
            ["timeZone"] = "tenant",
            ["whatsappNoticeApprovals"] = "on",
            ["whatsappNoticeReviews"] = "on",
            ["whatsappNoticeSpend"] = "on",
            ["whatsappNoticeVideos"] = "on",
            ["whatsappNoticeVideoReady"] = "off",
            ["whatsappNoticeDigest"] = "on",
            ["whatsappNoticeFailures"] = "on",
            ["whatsappQuietHours"] = "on",
            ["whatsappQuietStart"] = "22",
            ["whatsappQuietEnd"] = "7",
            ["consoleNoticeApprovals"] = "on",
            ["consoleNoticeFailures"] = "on",
            ["consoleNoticeVideoReady"] = "on",
            ["memoryPaused"] = "off"
        };

        Assert.Null(UserPreferencesPolicy.Validate(document));
        Assert.Equal(document.Count, UserPreferencesPolicy.Keys.Count);
    }

    [Fact]
    public void Validate_AcceptsAnEmptyDocument()
        => Assert.Null(UserPreferencesPolicy.Validate(new Dictionary<string, string?>()));

    [Theory]
    [InlineData("locale", "ja-JP")]
    [InlineData("locale", "pt-PT")]
    [InlineData("theme", "dark")]
    [InlineData("language", "en-US")]
    [InlineData("sendMode", "modifier")]
    [InlineData("timeZone", "browser")]
    public void Validate_AcceptsTheDocumentedValues(string key, string value)
        => Assert.Null(UserPreferencesPolicy.Validate(new Dictionary<string, string?> { [key] = value }));

    [Theory]
    [InlineData("theme", "purple")]
    [InlineData("language", "fr-FR")]
    [InlineData("theme", "Dark")]
    [InlineData("density", "")]
    [InlineData("locale", "xx-XX")]
    [InlineData("timeZone", "America/Sao_Paulo")]
    public void Validate_RefusesAValueOutsideTheWhitelist(string key, string value)
    {
        var error = UserPreferencesPolicy.Validate(new Dictionary<string, string?> { [key] = value });

        Assert.NotNull(error);
        Assert.Contains(key, error);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("token")]
    [InlineData("Theme")]
    [InlineData("")]
    public void Validate_RefusesAnUnknownKey(string key)
        => Assert.StartsWith("Unknown preference", UserPreferencesPolicy.Validate(new Dictionary<string, string?> { [key] = "x" }));

    [Fact]
    public void Validate_RefusesANullValueAndANullDocument()
    {
        Assert.NotNull(UserPreferencesPolicy.Validate(new Dictionary<string, string?> { ["theme"] = null }));
        Assert.NotNull(UserPreferencesPolicy.Validate(null));
    }

    [Fact]
    public void Validate_TruncatesALongUnknownKeyInTheMessage()
    {
        var error = UserPreferencesPolicy.Validate(new Dictionary<string, string?> { [new string('k', 500)] = "x" });

        Assert.NotNull(error);
        Assert.True(error.Length < 100);
    }
}
