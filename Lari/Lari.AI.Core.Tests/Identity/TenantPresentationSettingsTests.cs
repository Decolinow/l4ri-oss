using Lari.AI.Core.Identity.Configuration;
using Xunit;

namespace Lari.AI.Core.Tests.Identity;

public sealed class TenantPresentationSettingsTests
{
    [Fact]
    public void Defaults_AreEnglishUnitedStatesNoCurrencyAndUtc()
    {
        var defaults = new TenantPresentationSettings();

        Assert.Equal("en-US", defaults.Locale);
        Assert.Null(defaults.Currency);
        Assert.Equal("UTC", defaults.TimeZone);
        Assert.Equal(defaults, LariSystemSettings.CreateDefault("tenant-a").Presentation);
    }

    [Theory]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("  EN-us ", "en-US")]
    [InlineData("fr", "fr")]
    [InlineData("zh-hans-cn", "zh-Hans-CN")]
    public void Create_NormalisesLocale(string input, string expected)
    {
        var settings = TenantPresentationSettings.Create(input, null, null);

        Assert.Equal(expected, settings.Locale);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a locale")]
    [InlineData("xx-YY-zzzzzzzz")]
    [InlineData("1234")]
    [InlineData("en_US")]
    public void Create_RejectsInvalidLocale(string input)
    {
        var exception = Assert.Throws<ArgumentException>(
            () => TenantPresentationSettings.Create(input, null, null));

        Assert.Contains("locale", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Create_TreatsMissingLocaleAsDefault()
    {
        var settings = TenantPresentationSettings.Create(null, "BRL", "America/Sao_Paulo");

        Assert.Equal("en-US", settings.Locale);
        Assert.Equal("BRL", settings.Currency);
        Assert.Equal("America/Sao_Paulo", settings.TimeZone);
    }

    [Theory]
    [InlineData("BRL", "BRL")]
    [InlineData("usd", "USD")]
    [InlineData(" eur ", "EUR")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    public void Create_NormalisesOptionalCurrency(string? input, string? expected)
    {
        var settings = TenantPresentationSettings.Create("en-US", input, null);

        Assert.Equal(expected, settings.Currency);
    }

    [Theory]
    [InlineData("US")]
    [InlineData("DOLLAR")]
    [InlineData("US1")]
    [InlineData("ZZZ")]
    [InlineData("XXY")]
    public void Create_RejectsInvalidOrUnknownCurrency(string input)
    {
        var exception = Assert.Throws<ArgumentException>(
            () => TenantPresentationSettings.Create("en-US", input, null));

        Assert.Contains("currency", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("UTC", "UTC")]
    [InlineData("America/Sao_Paulo", "America/Sao_Paulo")]
    [InlineData("Europe/Lisbon", "Europe/Lisbon")]
    [InlineData(null, "UTC")]
    [InlineData("", "UTC")]
    public void Create_AcceptsKnownTimeZoneAndDefaultsToUtc(string? input, string expected)
    {
        var settings = TenantPresentationSettings.Create("en-US", null, input);

        Assert.Equal(expected, settings.TimeZone);
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("not a zone")]
    [InlineData("../etc/passwd")]
    public void Create_RejectsUnknownTimeZone(string input)
    {
        var exception = Assert.Throws<ArgumentException>(
            () => TenantPresentationSettings.Create("en-US", null, input));

        Assert.Contains("time zone", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryCreate_ReportsErrorWithoutThrowing()
    {
        var ok = TenantPresentationSettings.TryCreate("nope nope", null, null, out var settings, out var error);

        Assert.False(ok);
        Assert.Null(settings);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
