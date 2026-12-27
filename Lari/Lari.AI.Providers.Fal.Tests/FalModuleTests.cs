using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Providers.Fal.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Fal.Tests;

public sealed class FalModuleTests
{
    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddFal();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddFal_RegistersTheDescriptorAndTheVideoFactory()
    {
        using var provider = BuildProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("fal-media", descriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        var apiKey = Assert.Single(descriptor.Parameters, p => p.Name == "ApiKey");
        Assert.True(apiKey.IsRequired);
        Assert.True(apiKey.IsSecret);
        Assert.DoesNotContain(descriptor.Parameters, p => p.Name != "ApiKey" && p.IsSecret);
        var factory = Assert.Single(provider.GetServices<IVideoGenerationClientFactory>());
        Assert.Equal("fal-media", factory.ModuleName);
    }

    [Fact]
    public void Factory_WithoutAnApiKey_Throws()
    {
        using var provider = BuildProvider();
        var factory = provider.GetRequiredService<IVideoGenerationClientFactory>();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => factory.CreateClient("fal-media", new Dictionary<string, string>()));
    }

    [Fact]
    public void Factory_AppliesDefaults()
    {
        var options = FalImageToVideoGenerationClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ApiKey"] = "secret" });

        Assert.Equal("secret", options.ApiKey);
        Assert.Equal("https://queue.fal.run", options.BaseUrl);
        Assert.Equal("fal-ai/kling-video/v2.6/pro/image-to-video", options.ModelId);
        Assert.Equal("face drift, distorted hands, extra fingers, changed hairstyle", options.NegativePrompt);
        Assert.False(options.GenerateAudio);
        Assert.True(options.EnableSafetyChecker);
        Assert.Equal(3, options.PollIntervalSeconds);
        Assert.Equal(200, options.MaxPollAttempts);
        Assert.Equal(600, options.StartTimeoutSeconds);
        Assert.Equal(900, options.TimeoutSeconds);
        Assert.Equal(60, options.MaxRetryAfterSeconds);
        Assert.Equal(10, options.MaxDurationSeconds);
        Assert.Equal(["fal.media"], options.DownloadHostAllowlist);
        Assert.Equal(200_000_000, options.MaxDownloadBytes);
    }

    [Fact]
    public void Factory_ReadsOverridesFromTheModuleConfiguration()
    {
        var options = FalImageToVideoGenerationClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["GenerateAudio"] = "true",
            ["DownloadHostAllowlist"] = "fal.media, cdn.example.test, v3.fal.media",
            ["MaxDurationSeconds"] = "5"
        }, operatorHosts: ["fal.media", "cdn.example.test"]);

        Assert.True(options.GenerateAudio);
        Assert.Equal(["fal.media", "cdn.example.test", "v3.fal.media"], options.DownloadHostAllowlist);
        Assert.Equal(5, options.MaxDurationSeconds);
    }

    [Fact]
    public void Factory_TenantCanOnlyNarrowTheOperatorDownloadHosts()
    {
        var widened = FalImageToVideoGenerationClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["DownloadHostAllowlist"] = "evil.example, 127.0.0.1, notfal.media"
        });
        var narrowed = FalImageToVideoGenerationClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["DownloadHostAllowlist"] = "v3.fal.media, evil.example"
        });
        var untouched = FalImageToVideoGenerationClientFactory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "secret" });

        Assert.Empty(widened.DownloadHostAllowlist);
        Assert.Equal(["v3.fal.media"], narrowed.DownloadHostAllowlist);
        Assert.Equal(["fal.media"], untouched.DownloadHostAllowlist);
    }

    [Fact]
    public void TheOperatorDownloadHosts_AreReadFromHostConfiguration()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Providers:Fal:DownloadHostAllowlist"] = "a.example, b.example",
            ["Lari:Providers:Fal:DownloadHostAllowlist:0"] = "c.example"
        }).Build());
        services.AddFal();
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<FalOptions>>().Value;

        Assert.Equal(["a.example", "b.example"], options.DownloadHostAllowlist.Take(2));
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
        var guide = File.ReadAllText(Path.Combine(directory.FullName, "docs", "providers", "fal.md"));
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();

        foreach (var parameter in descriptor.Parameters)
        {
            Assert.Contains($"`{parameter.Name}`", guide);
        }
    }

    [Fact]
    public void EveryOptionHasADescriptorParameter()
    {
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();

        // AllowedBaseHosts is operator policy (host configuration), never a tenant parameter.
        foreach (var name in typeof(FalOptions).GetProperties().Select(p => p.Name).Where(n => n != nameof(FalOptions.AllowedBaseHosts)))
        {
            Assert.Contains(descriptor.Parameters, p => p.Name == name);
        }
    }
}
