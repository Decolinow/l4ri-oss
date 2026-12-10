using Lari.AI.Providers.VoiceStudio.Configuration;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

public sealed class VoiceStudioConfigReaderTests
{
    private static VoiceStudioOptions Build(params (string Key, string Value)[] values)
        => VoiceStudioConfigReader.Build(values.ToDictionary(v => v.Key, v => v.Value), Policy);

    // The operator lists the hosts these tests use; the tests of the policy itself build their own.
    private static readonly VoiceStudioHostPolicy Policy = new()
    {
        AllowedBaseHosts = ["voices.example.test", "localhost"],
        AllowInsecureLoopback = true
    };

    [Fact]
    public void Build_WithNothingConfigured_UsesTheDefaults()
    {
        var options = Build();

        Assert.Equal(VoiceStudioOptions.DefaultBaseUrl, options.BaseUrl);
        Assert.Equal(string.Empty, options.ApiKey);
        Assert.Equal("tts-1", options.ModelId);
        Assert.Equal("mp3", options.OutputFormat);
        Assert.Equal(1200, options.TimeoutSeconds);
        Assert.Equal(4096, options.MaxTextCharacters);
        Assert.Equal(50L * 1024 * 1024, options.MaxRequestBytes);
        Assert.Equal(50L * 1024 * 1024, options.MaxResponseBytes);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("")]
    public void Build_NonPositiveOrInvalidNumbers_FallBackToTheDefaults(string value)
    {
        var options = Build(
            ("TimeoutSeconds", value), ("MaxTextCharacters", value), ("MaxRequestBytes", value), ("MaxResponseBytes", value));

        Assert.Equal(VoiceStudioOptions.DefaultTimeoutSeconds, options.TimeoutSeconds);
        Assert.Equal(VoiceStudioOptions.DefaultMaxTextCharacters, options.MaxTextCharacters);
        Assert.Equal(VoiceStudioOptions.DefaultMaxAudioBytes, options.MaxRequestBytes);
        Assert.Equal(VoiceStudioOptions.DefaultMaxAudioBytes, options.MaxResponseBytes);
    }

    [Fact]
    public void Build_PositiveNumbersAndTrimmedValues_AreHonored()
    {
        var options = Build(
            ("BaseUrl", " https://voices.example.test/root "), ("ApiKey", " key "), ("ModelId", "engine"),
            ("OutputFormat", "WAV"), ("TimeoutSeconds", "7"), ("MaxTextCharacters", "10"),
            ("MaxRequestBytes", "11"), ("MaxResponseBytes", "12"));

        Assert.Equal("https://voices.example.test/root", options.BaseUrl);
        Assert.Equal("key", options.ApiKey);
        Assert.Equal("engine", options.ModelId);
        Assert.Equal("WAV", options.OutputFormat);
        Assert.Equal(7, options.TimeoutSeconds);
        Assert.Equal(10, options.MaxTextCharacters);
        Assert.Equal(11, options.MaxRequestBytes);
        Assert.Equal(12, options.MaxResponseBytes);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("/relative")]
    [InlineData("ftp://localhost/x")]
    [InlineData("https://user:pass@voices.example.test")]
    [InlineData("https://voices.example.test/?token=1")]
    [InlineData("https://voices.example.test/#frag")]
    public void Build_InvalidCredentialedOrQueryCarryingBaseUrl_Throws(string baseUrl)
        => Assert.Throws<ArgumentException>(() => Build(("BaseUrl", baseUrl)));

    [Theory]
    [InlineData("ogg")]
    [InlineData("m4a")]
    public void Build_UnsupportedOutputFormat_Throws(string format)
        => Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => Build(("OutputFormat", format)));

    [Theory]
    [InlineData("mp3")]
    [InlineData("OPUS")]
    [InlineData("aac")]
    [InlineData("flac")]
    [InlineData("wav")]
    [InlineData("pcm")]
    public void Build_SupportedOutputFormats_AreAccepted(string format)
        => Assert.Equal(format, Build(("OutputFormat", format)).OutputFormat);
}
