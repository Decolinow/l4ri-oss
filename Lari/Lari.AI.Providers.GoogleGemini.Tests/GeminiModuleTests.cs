using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiModuleTests
{
    private static ServiceProvider BuildProvider(Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build());
        services.AddGoogleGeminiMedia();
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string> Config(params (string Key, string Value)[] values)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = ApiKey };
        foreach (var (key, value) in values)
        {
            config[key] = value;
        }

        return config;
    }

    [Fact]
    public void AddGoogleGeminiMedia_RegistersTheDescriptorAndBothFactories()
    {
        using var provider = BuildProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("google-gemini-media", descriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        var apiKey = Assert.Single(descriptor.Parameters, p => p.Name == "ApiKey");
        Assert.True(apiKey.IsRequired);
        Assert.True(apiKey.IsSecret);
        Assert.DoesNotContain(descriptor.Parameters, p => p.Name != "ApiKey" && p.IsSecret);
        Assert.Equal("google-gemini-media", Assert.Single(provider.GetServices<IImageGenerationClientFactory>()).ModuleName);
        Assert.Equal("google-gemini-media", Assert.Single(provider.GetServices<IVideoGenerationClientFactory>()).ModuleName);
    }

    [Fact]
    public void TheFactoriesBuildClientsThatExposeTheOptionalPorts()
    {
        using var provider = BuildProvider();

        var image = provider.GetRequiredService<IImageGenerationClientFactory>().CreateClient("google-gemini-media", Config());
        var video = provider.GetRequiredService<IVideoGenerationClientFactory>().CreateClient("google-gemini-media", Config());

        Assert.IsAssignableFrom<IImageEditingClient>(image);
        Assert.IsAssignableFrom<IImageToVideoGenerationClient>(video);
        Assert.IsAssignableFrom<IAsyncGenerationClient<Lari.AI.Core.Generation.Domain.VideoGenerationRequest, Lari.AI.Core.Generation.Domain.VideoGenerationResult>>(video);
    }

    [Fact]
    public void WithoutAnApiKeyTheFactoriesThrow()
    {
        using var provider = BuildProvider();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => provider.GetRequiredService<IImageGenerationClientFactory>().CreateClient("google-gemini-media", new Dictionary<string, string>()));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => provider.GetRequiredService<IVideoGenerationClientFactory>().CreateClient("google-gemini-media", new Dictionary<string, string> { ["ApiKey"] = " " }));
    }

    [Fact]
    public void TheDefaultsFollowTheDecisions()
    {
        var options = GeminiOptionsBuilder.Build(Config());

        Assert.Equal("https://generativelanguage.googleapis.com", options.BaseUrl);
        Assert.Equal("2026-05-20", options.ApiRevision);
        Assert.Equal(GeminiImageApi.Interactions, options.ImageApi);
        Assert.Equal("gemini-nano-banana-2.1", options.ImageModel);
        Assert.Equal("1K", options.ImageSize);
        Assert.Equal("minimal", options.ThinkingLevel);
        Assert.Equal("gemini-omni-1.2-flash", options.VideoModel);
        Assert.Equal("720p", options.VideoResolution);
        Assert.Equal(10, options.MaxDurationSeconds);
        Assert.False(options.StoreInteractions);
        Assert.Equal(["generativelanguage.googleapis.com"], options.AllowedDownloadHosts);
        Assert.Equal(200_000_000, options.MaxDownloadBytes);
    }

    [Fact]
    public void ATenantCanOnlyLowerTheHostCeilings()
    {
        var capped = GeminiOptionsBuilder.Build(Config(
            ("ImageSize", "4K"), ("VideoResolution", "4K"), ("MaxDurationSeconds", "15"), ("TimeoutSeconds", "99999"), ("MaxRetries", "99"), ("MaxDownloadBytes", "999999999999")));
        var lower = GeminiOptionsBuilder.Build(Config(("ImageSize", "1k"), ("VideoResolution", "360P"), ("MaxDurationSeconds", "5")));

        Assert.Equal("2K", capped.ImageSize);
        Assert.Equal("720p", capped.VideoResolution);
        Assert.Equal(10, capped.MaxDurationSeconds);
        Assert.Equal(900, capped.TimeoutSeconds);
        Assert.Equal(4, capped.MaxRetries);
        Assert.Equal(GeminiHostPolicy.DefaultMaxDownloadBytes, capped.MaxDownloadBytes);
        Assert.Equal("1K", lower.ImageSize);
        Assert.Equal("360p", lower.VideoResolution);
        Assert.Equal(5, lower.MaxDurationSeconds);
    }

    [Fact]
    public void TheOperatorCanRaiseTheCeilingsExplicitly()
    {
        var policy = new GeminiHostPolicy { MaxImageSize = "4K", MaxVideoResolution = "1080p", MaxVideoDurationSeconds = 15 };

        var options = GeminiOptionsBuilder.Build(Config(("ImageSize", "4K"), ("VideoResolution", "1080p"), ("MaxDurationSeconds", "15")), policy);

        Assert.Equal("4K", options.ImageSize);
        Assert.Equal("1080p", options.VideoResolution);
        Assert.Equal(15, options.MaxDurationSeconds);
    }

    [Fact]
    public void TheModelNeverGeneratesAboveTheAbsoluteDurationLimit()
    {
        var options = GeminiOptionsBuilder.Build(Config(("MaxDurationSeconds", "60")), new GeminiHostPolicy { MaxVideoDurationSeconds = 60 });

        Assert.Equal(15, options.MaxDurationSeconds);
    }

    [Fact]
    public void StoringInteractionsNeedsBothTheHostAndTheTenant()
    {
        var tenantOnly = GeminiOptionsBuilder.Build(Config(("StoreInteractions", "true")));
        var hostOnly = GeminiOptionsBuilder.Build(Config(), new GeminiHostPolicy { AllowStoreInteractions = true });
        var both = GeminiOptionsBuilder.Build(Config(("StoreInteractions", "true")), new GeminiHostPolicy { AllowStoreInteractions = true });

        Assert.False(tenantOnly.StoreInteractions);
        Assert.False(hostOnly.StoreInteractions);
        Assert.True(both.StoreInteractions);
    }

    [Fact]
    public void ATenantCanOnlyNarrowTheDownloadHosts()
    {
        var policy = new GeminiHostPolicy { AllowedDownloadHosts = ["generativelanguage.googleapis.com", "cdn.example.test"] };

        var widened = GeminiOptionsBuilder.Build(Config(("AllowedDownloadHosts", "evil.example, 127.0.0.1, notexample.test")), policy);
        var narrowed = GeminiOptionsBuilder.Build(Config(("AllowedDownloadHosts", "cdn.example.test, evil.example")), policy);
        var untouched = GeminiOptionsBuilder.Build(Config(), policy);

        Assert.Empty(widened.AllowedDownloadHosts);
        Assert.Equal(["cdn.example.test"], narrowed.AllowedDownloadHosts);
        Assert.Equal(2, untouched.AllowedDownloadHosts.Count);
    }

    [Theory]
    [InlineData("http://generativelanguage.googleapis.com")]
    [InlineData("https://evil.example")]
    [InlineData("https://generativelanguage.googleapis.com.evil.example")]
    [InlineData("https://user:pass@generativelanguage.googleapis.com")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://localhost")]
    [InlineData("https://169.254.169.254")]
    [InlineData("not a url")]
    public void ABaseUrlOutsideTheHostListIsRefusedSoTheKeyCannotLeave(string baseUrl)
    {
        Assert.Throws<ArgumentException>(() => GeminiOptionsBuilder.Build(Config(("BaseUrl", baseUrl))));
    }

    [Fact]
    public void ABaseUrlOnAnOperatorListedHostOrLocalAddressIsAccepted()
    {
        var proxy = GeminiOptionsBuilder.Build(
            Config(("BaseUrl", "https://gemini-proxy.example.test")), new GeminiHostPolicy { AllowedBaseHosts = ["gemini-proxy.example.test"] });
        var local = GeminiOptionsBuilder.Build(
            Config(("BaseUrl", "https://127.0.0.1:8443")), new GeminiHostPolicy { AllowedBaseHosts = ["127.0.0.1"] });
        var suffixDoesNotCoverIp = () => GeminiOptionsBuilder.Build(
            Config(("BaseUrl", "https://127.0.0.1")), new GeminiHostPolicy { AllowedBaseHosts = ["0.0.1"] });

        Assert.Equal("https://gemini-proxy.example.test", proxy.BaseUrl);
        Assert.Equal("https://127.0.0.1:8443", local.BaseUrl);
        Assert.Throws<ArgumentException>(suffixDoesNotCoverIp);
    }

    [Theory]
    [InlineData("ImageModel", "gemini/../../evil")]
    [InlineData("ImageModel", "model:generateContent?key=x")]
    [InlineData("VideoModel", "a b")]
    [InlineData("ApiRevision", "2026-05-20\r\nX-Evil: 1")]
    [InlineData("ImageApi", "legacy")]
    [InlineData("ThinkingLevel", "extreme")]
    [InlineData("ImageSize", "8K")]
    [InlineData("VideoResolution", "8k")]
    public void InvalidParametersAreRefused(string key, string value)
    {
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => GeminiOptionsBuilder.Build(Config((key, value))));
    }

    [Fact]
    public void TheFlashLiteImageModelDefaultsToGenerateContentAndAnExplicitValueWins()
    {
        Assert.Equal(GeminiImageApi.GenerateContent, GeminiOptionsBuilder.Build(Config(("ImageModel", "gemini-3.1-flash-lite-image"))).ImageApi);
        Assert.Equal(GeminiImageApi.Interactions, GeminiOptionsBuilder.Build(Config(("ImageModel", "gemini-3.1-flash-lite-image"), ("ImageApi", "interactions"))).ImageApi);
        Assert.Equal(GeminiImageApi.Interactions, GeminiOptionsBuilder.Build(Config(("ImageModel", "gemini-nano-banana-2.1"))).ImageApi);
    }

    [Fact]
    public void GenerateContentAndAnotherThinkingLevelAreAccepted()
    {
        var options = GeminiOptionsBuilder.Build(Config(("ImageApi", "generate-content"), ("ThinkingLevel", "Low")));

        Assert.Equal(GeminiImageApi.GenerateContent, options.ImageApi);
        Assert.Equal("low", options.ThinkingLevel);
    }

    [Fact]
    public void TheHostPolicyIsReadFromHostConfiguration()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Lari:Providers:GoogleGemini:AllowedBaseHosts"] = "a.example, b.example",
            ["Lari:Providers:GoogleGemini:AllowedDownloadHosts:0"] = "c.example",
            ["Lari:Providers:GoogleGemini:MaxImageSize"] = "4k",
            ["Lari:Providers:GoogleGemini:MaxVideoResolution"] = "1080p",
            ["Lari:Providers:GoogleGemini:MaxVideoDurationSeconds"] = "15",
            ["Lari:Providers:GoogleGemini:MaxImageCount"] = "2",
            ["Lari:Providers:GoogleGemini:MaxRetries"] = "0",
            ["Lari:Providers:GoogleGemini:AllowStoreInteractions"] = "true",
            ["Lari:Providers:GoogleGemini:AllowPrivateDestinations"] = "true"
        });

        var policy = provider.GetRequiredService<IOptions<GeminiHostPolicy>>().Value;

        Assert.Equal(["a.example", "b.example"], policy.AllowedBaseHosts);
        Assert.Equal(["c.example"], policy.AllowedDownloadHosts);
        Assert.Equal("4K", policy.MaxImageSize);
        Assert.Equal("1080p", policy.MaxVideoResolution);
        Assert.Equal(15, policy.MaxVideoDurationSeconds);
        Assert.Equal(2, policy.MaxImageCount);
        Assert.Equal(0, policy.MaxRetries);
        Assert.True(policy.AllowStoreInteractions);
        Assert.True(policy.AllowPrivateDestinations);
    }

    [Fact]
    public void TheHostPolicyDefaultsAreTheConservativeOnes()
    {
        using var provider = BuildProvider();

        var policy = provider.GetRequiredService<IOptions<GeminiHostPolicy>>().Value;

        Assert.Equal("2K", policy.MaxImageSize);
        Assert.Equal("720p", policy.MaxVideoResolution);
        Assert.Equal(10, policy.MaxVideoDurationSeconds);
        Assert.False(policy.AllowStoreInteractions);
        Assert.False(policy.AllowPrivateDestinations);
        Assert.Equal(["generativelanguage.googleapis.com"], policy.AllowedBaseHosts);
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
        var guide = File.ReadAllText(Path.Combine(directory.FullName, "docs", "providers", "gemini.md"));
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();

        foreach (var parameter in descriptor.Parameters)
        {
            Assert.Contains($"`{parameter.Name}`", guide);
        }
    }

    [Fact]
    public void TheChatModuleOffersAnAgentOverridableThinkingLevelAndLowerableLimits()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddGoogleGeminiChat();
        var descriptor = services.BuildServiceProvider().GetServices<ModuleDescriptor>().Single(d => d.Name == "google-gemini");
        var parameters = descriptor.Parameters.ToDictionary(p => p.Name);

        Assert.True(parameters["DefaultThinkingLevel"].AgentOverridable);
        Assert.Equal(["minimal", "low", "medium", "high"], parameters["DefaultThinkingLevel"].AllowedValues!.Select(o => o.Value));
        Assert.True(parameters["MaxRetries"].AgentOverridable && parameters["MaxRetries"].AgentOverrideCeiling);
        Assert.True(parameters["ChatTimeoutSeconds"].AgentOverridable && parameters["ChatTimeoutSeconds"].AgentOverrideCeiling);
    }
}
