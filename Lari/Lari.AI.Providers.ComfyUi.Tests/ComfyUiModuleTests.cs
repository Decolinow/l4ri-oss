using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiModuleTests
{
    private const string Tenant = "tenant-a";

    private static ServiceProvider BuildProvider(Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build());
        services.AddComfyUi();
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string> TenantConfig(Action<Dictionary<string, string>>? tweak = null)
    {
        var config = new Dictionary<string, string>
        {
            ["BaseUrl"] = BaseUrl,
            ["AuthToken"] = Token,
            ["WorkflowTemplate"] = FixtureFile.ReadText("workflow-sdxl.json"),
            ["Checkpoint"] = Checkpoint
        };
        tweak?.Invoke(config);
        return config;
    }

    private static Dictionary<string, string?> HostSettings() => new()
    {
        ["Lari:Providers:ComfyUi:AllowedBaseUrls"] = "http://127.0.0.1:8188, https://comfy.example.test",
        ["Lari:Providers:ComfyUi:AllowedCheckpoints"] = Checkpoint
    };

    [Fact]
    public void AddComfyUi_RegistersTheDescriptorAndTheImageFactory()
    {
        using var provider = BuildProvider(HostSettings());

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("comfyui-media", descriptor.Name);
        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        Assert.Equal(
            ["BaseUrl", "AuthToken", "WorkflowTemplate", "WorkflowTemplateId", "ImageToImageWorkflowTemplate", "MultiReferenceWorkflowTemplate", "InpaintWorkflowTemplate", "Profiles", "ImageToImageDenoise", "Checkpoint", "Width", "Height", "Steps", "Cfg", "Sampler", "NegativePrompt",
                "AspectRatioSizes", "TimeoutSeconds", "PollIntervalSeconds", "MaxQueueDepth", "MaxDownloadBytes", "MaxConcurrency"],
            descriptor.Parameters.Select(p => p.Name).ToArray());
        Assert.Equal(["AuthToken"], descriptor.Parameters.Where(p => p.IsSecret).Select(p => p.Name).ToArray());
        Assert.Equal(["BaseUrl", "WorkflowTemplate"], descriptor.Parameters.Where(p => p.IsRequired).Select(p => p.Name).ToArray());
        var factory = Assert.Single(provider.GetServices<IImageGenerationClientFactory>());
        Assert.Equal("comfyui-media", factory.ModuleName);

        var client = factory.CreateClient("comfyui-media", TenantConfig());
        Assert.IsAssignableFrom<IImageEditingClient>(client);
    }

    [Fact]
    public void Factory_BuildsAClient_ForAnAllowlistedBaseUrl()
    {
        using var provider = BuildProvider(HostSettings());
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.IsType<ComfyUiImageGenerationClient>(factory.CreateClient("comfyui-media", TenantConfig()));
        Assert.IsType<ComfyUiImageGenerationClient>(
            factory.CreateClient("comfyui-media", TenantConfig(c => c["BaseUrl"] = "https://comfy.example.test/")));
    }

    [Theory]
    [InlineData("http://127.0.0.1:9999")]
    [InlineData("http://10.0.0.7:8188")]
    [InlineData("https://other.example.test")]
    [InlineData("http://127.0.0.1:8188/other")]
    public void Factory_RefusesABaseUrlOutsideTheHostAllowlist(string baseUrl)
    {
        using var provider = BuildProvider(HostSettings());
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        var failure = Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => factory.CreateClient("comfyui-media", TenantConfig(c => c["BaseUrl"] = baseUrl)));

        Assert.Contains("allowlist", failure.Message);
        Assert.DoesNotContain(Token, failure.Message);
    }

    [Fact]
    public void Factory_RefusesEveryBaseUrl_WhenTheHostListsNone()
    {
        using var provider = BuildProvider();
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("comfyui-media", TenantConfig()));
    }

    [Fact]
    public void Factory_AllowsTheBaseUrlTheHostPins()
    {
        using var provider = BuildProvider(new() { ["Modules:comfyui-media:BaseUrl"] = BaseUrl, ["Lari:Providers:ComfyUi:AllowedCheckpoints"] = Checkpoint });
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.NotNull(factory.CreateClient("comfyui-media", TenantConfig()));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => factory.CreateClient("comfyui-media", TenantConfig(c => c["BaseUrl"] = "http://127.0.0.1:8189")));
    }

    [Theory]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://[fd00:ec2::254]")]
    [InlineData("http://metadata.google.internal")]
    public void Factory_RefusesLinkLocalAndMetadata_EvenIfTheAllowlistNamesThem(string baseUrl)
    {
        using var provider = BuildProvider(new() { ["Lari:Providers:ComfyUi:AllowedBaseUrls"] = baseUrl });
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("comfyui-media", TenantConfig(c => c["BaseUrl"] = baseUrl)));
    }

    [Fact]
    public void Factory_RequiresTheBaseUrlAndTheTemplate()
    {
        using var provider = BuildProvider(HostSettings());
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("comfyui-media", TenantConfig(c => c.Remove("BaseUrl"))));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("comfyui-media", TenantConfig(c => c.Remove("WorkflowTemplate"))));
    }

    [Fact]
    public void Factory_RefusesATemplateOutsideTheHostPolicy()
    {
        using var provider = BuildProvider(HostSettings());
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();
        var template = FixtureFile.ReadText("workflow-sdxl.json").Replace("SaveImage", "SaveImageWebsocket");

        Assert.ThrowsAny<Exception>(() => factory.CreateClient("comfyui-media", TenantConfig(c => c["WorkflowTemplate"] = template)));
    }

    [Fact]
    public void BuildOptions_AppliesDefaults_AndClampsTenantLimitsToTheCeilings()
    {
        var defaults = Factory.BuildOptions(TenantConfig());

        Assert.Equal(1024, defaults.Width);
        Assert.Equal(20, defaults.Steps);
        Assert.Equal(180, defaults.TimeoutSeconds);
        Assert.Equal(1.5, defaults.PollIntervalSeconds);
        Assert.Equal(5, defaults.MaxQueueDepth);
        Assert.Equal(25_000_000, defaults.MaxDownloadBytes);
        Assert.Equal(1, defaults.MaxConcurrency);

        var greedy = Factory.BuildOptions(TenantConfig(c =>
        {
            c["TimeoutSeconds"] = "999999";
            c["PollIntervalSeconds"] = "0.01";
            c["MaxQueueDepth"] = "100000";
            c["MaxDownloadBytes"] = "99999999999";
            c["MaxConcurrency"] = "500";
        }));

        Assert.Equal(ComfyUiHostPolicy.DefaultMaxTimeoutSeconds, greedy.TimeoutSeconds);
        Assert.Equal(1, greedy.PollIntervalSeconds);
        Assert.Equal(ComfyUiHostPolicy.DefaultMaxQueueDepth, greedy.MaxQueueDepth);
        Assert.Equal(ComfyUiHostPolicy.DefaultMaxDownloadBytes, greedy.MaxDownloadBytes);
        Assert.Equal(ComfyUiHostPolicy.DefaultMaxConcurrency, greedy.MaxConcurrency);
    }

    [Fact]
    public void HostPolicy_ReadsListsAndLimitsFromConfiguration()
    {
        using var provider = BuildProvider(new()
        {
            ["Lari:Providers:ComfyUi:AllowedClassTypes"] = "KSampler,SaveImage",
            ["Lari:Providers:ComfyUi:AllowedDiffusionModels"] = "z_image_turbo_nvfp4.safetensors",
            ["Lari:Providers:ComfyUi:AllowedTextEncoders"] = "qwen_3_4b_fp4_mixed.safetensors",
            ["Lari:Providers:ComfyUi:AllowedVaes"] = "ae.safetensors",
            ["Lari:Providers:ComfyUi:AllowedLoras"] = "persona/style.safetensors",
            ["Lari:Providers:ComfyUi:AllowedBaseUrls:0"] = "http://127.0.0.1:8188",
            ["Lari:Providers:ComfyUi:MaxPixels"] = "1000000",
            ["Lari:Providers:ComfyUi:AllowInterrupt"] = "true",
            ["Lari:Providers:ComfyUi:MaxSamplerNodes"] = "2",
            ["Lari:Providers:ComfyUi:MaxSaveNodes"] = "3",
            ["Lari:Providers:ComfyUi:MaxLatentNodes"] = "5",
            ["Lari:Providers:ComfyUi:MaxTotalSteps"] = "77",
            ["Lari:Providers:ComfyUi:MaxTimeoutSeconds"] = "120",
            ["Lari:Providers:ComfyUi:MaxConcurrency"] = "2",
            ["Lari:Providers:ComfyUi:MaxQueueDepth"] = "9",
            ["Lari:Providers:ComfyUi:MaxDownloadBytes"] = "5000000"
        });

        var policy = provider.GetRequiredService<IOptions<ComfyUiHostPolicy>>().Value;

        Assert.Equal(["KSampler", "SaveImage"], policy.AllowedClassTypes);
        Assert.Equal(["http://127.0.0.1:8188"], policy.AllowedBaseUrls);
        Assert.Equal(1_000_000, policy.MaxPixels);
        Assert.True(policy.AllowInterrupt);
        Assert.Empty(policy.AllowedCheckpoints);
        Assert.Equal(["z_image_turbo_nvfp4.safetensors"], policy.AllowedDiffusionModels);
        Assert.Equal(["qwen_3_4b_fp4_mixed.safetensors"], policy.AllowedTextEncoders);
        Assert.Equal(["ae.safetensors"], policy.AllowedVaes);
        Assert.Equal(["persona/style.safetensors"], policy.AllowedLoras);
        Assert.Equal((2, 3, 5, 77), (policy.MaxSamplerNodes, policy.MaxSaveNodes, policy.MaxLatentNodes, policy.MaxTotalSteps));
        Assert.Equal((120, 2, 9, 5_000_000L), (policy.MaxTimeoutSeconds, policy.MaxConcurrency, policy.MaxQueueDepth, policy.MaxDownloadBytes));
    }

    [Fact]
    public void HostPolicy_ClassTypePresetIsOptInAndAddsToTheDefaultList()
    {
        using var provider = BuildProvider(new() { ["Lari:Providers:ComfyUi:AllowedClassTypePresets"] = "flux2-unet" });

        var policy = provider.GetRequiredService<IOptions<ComfyUiHostPolicy>>().Value;

        Assert.All(ComfyUiHostPolicy.DefaultAllowedClassTypes.Concat(ComfyUiHostPolicy.Flux2UnetClassTypes), type => Assert.Contains(type, policy.AllowedClassTypes));
        Assert.Empty(policy.AllowedDiffusionModels);
    }

    [Fact]
    public void HostPolicy_UnknownClassTypePresetFailsClosed()
    {
        using var provider = BuildProvider(new() { ["Lari:Providers:ComfyUi:AllowedClassTypePresets"] = "everything" });

        var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOptions<ComfyUiHostPolicy>>().Value);

        Assert.Contains("everything", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HostPolicy_DefaultsAreClosed()
    {
        using var provider = BuildProvider();

        var policy = provider.GetRequiredService<IOptions<ComfyUiHostPolicy>>().Value;

        Assert.Empty(policy.AllowedBaseUrls);
        Assert.Empty(policy.AllowedCheckpoints);
        Assert.Empty(policy.AllowedDiffusionModels);
        Assert.Empty(policy.AllowedTextEncoders);
        Assert.Empty(policy.AllowedVaes);
        Assert.Empty(policy.AllowedLoras);
        Assert.False(policy.AllowInterrupt);
        Assert.Equal(ComfyUiHostPolicy.DefaultAllowedClassTypes, policy.AllowedClassTypes);
    }

    [Fact]
    public async Task TenantAwareProvider_ResolvesTheClientOnlyForAnEnabledTenant_FromHostConfigAndTenantValues()
    {
        using var services = BuildProvider(HostSettings());
        var enablement = new InMemoryModuleEnablementStore();
        var store = new InMemoryModuleConfigStore();
        var factories = services.GetServices<IImageGenerationClientFactory>();
        var descriptors = services.GetServices<ModuleDescriptor>().ToArray();
        var registry = new StaticRegistry(descriptors);
        foreach (var (name, value) in TenantConfig().Where(pair => pair.Key is not "AuthToken"))
        {
            await store.UpsertAsync(
                new ModuleConfigValue(Tenant, "comfyui-media", name, value, IsSecret: false, DateTimeOffset.UtcNow, "admin"),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        var provider = new TenantAwareImageGenerationClientProvider(enablement, factories, store, null, registry);

        // Not enabled: refused.
        await Assert.ThrowsAnyAsync<Exception>(async () => await provider.GetClientAsync("comfyui-media", Tenant, TestContext.Current.CancellationToken));

        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "comfyui-media", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var client = await provider.GetClientAsync("comfyui-media", Tenant, TestContext.Current.CancellationToken);

        Assert.IsType<ComfyUiImageGenerationClient>(client);
        Assert.Contains("comfyui-media", provider.GetRegisteredClientNames());
    }

    [Fact]
    public async Task TenantAwareProvider_RefusesATenantBaseUrlThatTheHostDidNotAllow()
    {
        using var services = BuildProvider(HostSettings());
        var enablement = new InMemoryModuleEnablementStore();
        var store = new InMemoryModuleConfigStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "comfyui-media", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        foreach (var (name, value) in TenantConfig(c => c["BaseUrl"] = "http://127.0.0.1:6666"))
        {
            await store.UpsertAsync(
                new ModuleConfigValue(Tenant, "comfyui-media", name, value, IsSecret: false, DateTimeOffset.UtcNow, "admin"),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        var provider = new TenantAwareImageGenerationClientProvider(
            enablement, services.GetServices<IImageGenerationClientFactory>(), store, null,
            new StaticRegistry(services.GetServices<ModuleDescriptor>().ToArray()));

        await Assert.ThrowsAsync<Lari.AI.Core.Shared.Errors.LariException>(
            async () => await provider.GetClientAsync("comfyui-media", Tenant, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TenantAwareProvider_GivesTheComfyUiScopeTheRealTenant()
    {
        using var services = BuildProvider(HostSettings());
        var enablement = new InMemoryModuleEnablementStore();
        var store = new InMemoryModuleConfigStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "comfyui-media", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        foreach (var (name, value) in TenantConfig().Where(pair => pair.Key is not "AuthToken"))
        {
            await store.UpsertAsync(
                new ModuleConfigValue(Tenant, "comfyui-media", name, value, IsSecret: false, DateTimeOffset.UtcNow, "admin"),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        var capturing = new CapturingFactory(services.GetServices<IImageGenerationClientFactory>().Single());
        var provider = new TenantAwareImageGenerationClientProvider(
            enablement, [capturing], store, null, new StaticRegistry(services.GetServices<ModuleDescriptor>().ToArray()));

        var client = await provider.GetClientAsync("comfyui-media", Tenant, TestContext.Current.CancellationToken);

        Assert.IsType<ComfyUiImageGenerationClient>(client);
        Assert.Equal(Tenant, capturing.Config!["TenantId"]);
        Assert.Equal("tenant:" + Tenant, ComfyUiImageGenerationClientFactory.ResolveScope(capturing.Config));
    }

    private sealed class CapturingFactory(IImageGenerationClientFactory inner) : IImageGenerationClientFactory
    {
        public IReadOnlyDictionary<string, string>? Config { get; private set; }

        public string ModuleName => inner.ModuleName;

        public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            Config = new Dictionary<string, string>(config);
            return inner.CreateClient(moduleName, config);
        }
    }

    private static class Factory
    {
        public static ComfyUiOptions BuildOptions(IReadOnlyDictionary<string, string> config, ComfyUiHostPolicy? policy = null)
            => ComfyUiImageGenerationClientFactory.BuildOptions(config, policy ?? new ComfyUiHostPolicy());
    }

    private sealed class StaticRegistry(IReadOnlyList<ModuleDescriptor> descriptors) : Lari.AI.Core.Modules.Ports.IModuleRegistry
    {
        public IReadOnlyList<ModuleDescriptor> ListRegistered() => descriptors;

    }
}
