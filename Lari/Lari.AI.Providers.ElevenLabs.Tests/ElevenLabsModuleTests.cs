using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Speech;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests;

public sealed class ElevenLabsModuleTests
{
    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddElevenLabs();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddElevenLabs_RegistersTheDescriptorAndTheSpeechFactory()
    {
        using var provider = BuildProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("elevenlabs-media", descriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        var apiKey = Assert.Single(descriptor.Parameters, p => p.Name == "ApiKey");
        Assert.True(apiKey.IsRequired);
        Assert.True(apiKey.IsSecret);
        Assert.DoesNotContain(descriptor.Parameters, p => p.Name != "ApiKey" && p.IsSecret);
        var factory = Assert.Single(provider.GetServices<ISpeechSynthesisClientFactory>());
        Assert.Equal("elevenlabs-media", factory.ModuleName);
        var designFactory = Assert.Single(provider.GetServices<IVoiceDesignClientFactory>());
        Assert.Equal("elevenlabs-media", designFactory.ModuleName);
    }

    [Fact]
    public void Factory_WithoutAnApiKey_Throws()
    {
        using var provider = BuildProvider();
        var factory = provider.GetRequiredService<ISpeechSynthesisClientFactory>();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => factory.CreateClient("elevenlabs-media", new Dictionary<string, string>()));
    }

    [Fact]
    public void Factory_AppliesDefaults()
    {
        var options = ElevenLabsSpeechSynthesisClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ApiKey"] = "secret" });

        Assert.Equal("secret", options.ApiKey);
        Assert.Equal("https://api.elevenlabs.io", options.BaseUrl);
        Assert.Equal("eleven_flash_v2_5", options.ModelId);
        Assert.Equal("", options.DefaultVoiceId);
        Assert.Equal("mp3_44100_128", options.OutputFormat);
        Assert.Equal("eleven_multilingual_ttv_v2", options.DesignModelId);
        Assert.Equal("mp3_44100_128", options.DesignOutputFormat);
        Assert.Equal(0.55, options.Stability);
        Assert.Equal(0.75, options.SimilarityBoost);
        Assert.Equal(0.0, options.Style);
        Assert.Equal(1.0, options.Speed);
        Assert.Equal("auto", options.ApplyTextNormalization);
        Assert.Equal(10000, options.MaxTextCharacters);
        Assert.Equal(120, options.TimeoutSeconds);
        Assert.Equal(60, options.MaxRetryAfterSeconds);
        Assert.Equal(3, options.MaxRetries);
        Assert.Equal(2, options.RetryBaseDelaySeconds);
        Assert.False(options.ZeroRetention);
    }

    [Fact]
    public void Factory_ReadsOverridesFromTheModuleConfiguration()
    {
        var options = ElevenLabsSpeechSynthesisClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["ModelId"] = "eleven_flash_v2_5",
            ["Stability"] = "0.3",
            ["MaxRetries"] = "1",
            ["MaxRetryAfterSeconds"] = "5"
        });

        Assert.Equal("eleven_flash_v2_5", options.ModelId);
        Assert.Equal(0.3, options.Stability);
        Assert.Equal(1, options.MaxRetries);
        Assert.Equal(5, options.MaxRetryAfterSeconds);
    }

    [Fact]
    public void EveryOptionHasADescriptorParameter()
    {
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();
        var optionNames = typeof(ElevenLabsOptions).GetProperties().Select(p => p.Name);

        foreach (var name in optionNames)
        {
            Assert.Contains(descriptor.Parameters, p => p.Name == name);
        }
    }

    [Fact]
    public void Factory_WithANonHttpsBaseUrl_Throws()
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret", ["BaseUrl"] = "http://api.elevenlabs.io" };

        Assert.Throws<ArgumentException>(() => ElevenLabsSpeechSynthesisClientFactory.BuildOptions(config));
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("https://elevenlabs.io.evil.example")]
    [InlineData("https://notelevenlabs.io")]
    [InlineData("/relative/path")]
    public void Factory_WithABaseUrlOutsideTheAllowedHosts_Throws(string baseUrl)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret", ["BaseUrl"] = baseUrl };

        Assert.Throws<ArgumentException>(() => ElevenLabsSpeechSynthesisClientFactory.BuildOptions(config));
    }

    [Theory]
    [InlineData("https://api.elevenlabs.io")]
    [InlineData("https://api.us.elevenlabs.io")]
    [InlineData("https://elevenlabs.io")]
    public void Factory_WithAnAllowedBaseUrl_Succeeds(string baseUrl)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret", ["BaseUrl"] = baseUrl };

        var options = ElevenLabsSpeechSynthesisClientFactory.BuildOptions(config);

        Assert.Equal(baseUrl, options.BaseUrl);
    }

    [Fact]
    public void Factory_AcceptsAnOperatorListedHost()
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret", ["BaseUrl"] = "https://eleven.elevenlabs.test" };

        var options = ElevenLabsSpeechSynthesisClientFactory.BuildOptions(
            config, new ElevenLabsHostPolicy { AllowedBaseHosts = ["elevenlabs.test"] });

        Assert.Equal(["elevenlabs.test"], options.AllowedBaseHosts);
    }

    [Fact]
    public void Factory_AppliesTheResponseCapDefault()
    {
        var options = ElevenLabsSpeechSynthesisClientFactory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "secret" });

        Assert.Equal(50L * 1024 * 1024, options.MaxResponseBytes);
        Assert.Equal(["elevenlabs.io"], options.AllowedBaseHosts);
    }
    [Fact]
    public void TheGuideDocumentsEveryModuleParameter()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Lari.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var guide = File.ReadAllText(Path.Combine(directory.FullName, "docs", "providers", "elevenlabs.md"));
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();

        foreach (var parameter in descriptor.Parameters)
        {
            Assert.Contains($"`{parameter.Name}`", guide);
        }
    }
}
