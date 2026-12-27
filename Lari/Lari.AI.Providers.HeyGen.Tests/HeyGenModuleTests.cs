using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Providers.HeyGen.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.HeyGen.Tests;

public sealed class HeyGenModuleTests
{
    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddHeyGen();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddHeyGen_RegistersTheDescriptorAndTheTalkingAvatarFactory()
    {
        using var provider = BuildProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("heygen-media", descriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        var apiKey = Assert.Single(descriptor.Parameters, p => p.Name == "ApiKey");
        Assert.True(apiKey.IsRequired);
        Assert.True(apiKey.IsSecret);
        Assert.DoesNotContain(descriptor.Parameters, p => p.Name != "ApiKey" && p.IsSecret);
        var factory = Assert.Single(provider.GetServices<ITalkingAvatarGenerationClientFactory>());
        Assert.Equal("heygen-media", factory.ModuleName);
    }

    [Fact]
    public void Factory_WithoutAnApiKey_Throws()
    {
        using var provider = BuildProvider();
        var factory = provider.GetRequiredService<ITalkingAvatarGenerationClientFactory>();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => factory.CreateClient("heygen-media", new Dictionary<string, string>()));
    }

    [Fact]
    public void Factory_AppliesDefaults()
    {
        var options = HeyGenTalkingAvatarClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ApiKey"] = "secret" });

        Assert.Equal("secret", options.ApiKey);
        Assert.Equal("https://api.heygen.com", options.BaseUrl);
        Assert.Equal("image", options.Mode);
        Assert.Equal("720p", options.Resolution);
        Assert.Equal("9:16", options.AspectRatio);
        Assert.Equal("cover", options.Fit);
        Assert.Equal(string.Empty, options.Engine);
        Assert.Equal(string.Empty, options.Expressiveness);
        Assert.Equal(string.Empty, options.DefaultVoiceId);
        Assert.Equal(5, options.PollIntervalSeconds);
        Assert.Equal(240, options.MaxPollAttempts);
        Assert.Equal(1800, options.TimeoutSeconds);
        Assert.Equal(60, options.MaxRetryAfterSeconds);
        Assert.Equal(180, options.MaxDurationSeconds);
        Assert.True(options.PreferAssetUpload);
        Assert.False(options.EnablePersistentAvatars);
        Assert.Equal(["heygen.ai"], options.DownloadHostAllowlist);
        Assert.Equal(500_000_000, options.MaxDownloadBytes);
    }

    [Fact]
    public void Factory_ReadsOverridesFromTheModuleConfiguration()
    {
        var options = HeyGenTalkingAvatarClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["Engine"] = "avatar_iv",
            ["EnablePersistentAvatars"] = "true",
            ["PreferAssetUpload"] = "false",
            ["DownloadHostAllowlist"] = "heygen.ai, cdn.example.test, files.heygen.ai"
        }, operatorHosts: ["heygen.ai", "cdn.example.test"]);

        Assert.Equal("avatar_iv", options.Engine);
        Assert.True(options.EnablePersistentAvatars);
        Assert.False(options.PreferAssetUpload);
        Assert.Equal(["heygen.ai", "cdn.example.test", "files.heygen.ai"], options.DownloadHostAllowlist);
    }

    [Fact]
    public void Factory_TenantCanOnlyNarrowTheOperatorDownloadHosts()
    {
        var widened = HeyGenTalkingAvatarClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["DownloadHostAllowlist"] = "evil.example, 127.0.0.1, notheygen.ai"
        });
        var narrowed = HeyGenTalkingAvatarClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ApiKey"] = "secret",
            ["DownloadHostAllowlist"] = "files.heygen.ai, evil.example"
        });

        Assert.Empty(widened.DownloadHostAllowlist);
        Assert.Equal(["files.heygen.ai"], narrowed.DownloadHostAllowlist);
    }

    [Fact]
    public void TheOperatorDownloadHosts_AreReadFromHostConfiguration()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Providers:HeyGen:DownloadHostAllowlist"] = "a.example, b.example"
        }).Build());
        services.AddHeyGen();
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HeyGenOptions>>().Value;

        Assert.Equal(["a.example", "b.example"], options.DownloadHostAllowlist);
    }

    [Fact]
    public void EveryOptionHasADescriptorParameter()
    {
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();

        foreach (var name in typeof(HeyGenOptions).GetProperties().Select(p => p.Name))
        {
            Assert.Contains(descriptor.Parameters, p => p.Name == name);
        }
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
        var guide = File.ReadAllText(Path.Combine(directory.FullName, "docs", "providers", "heygen.md"));
        using var provider = BuildProvider();
        var descriptor = provider.GetRequiredService<ModuleDescriptor>();

        foreach (var parameter in descriptor.Parameters)
        {
            Assert.Contains($"`{parameter.Name}`", guide);
        }
    }
}
