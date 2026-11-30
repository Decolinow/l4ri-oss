using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers.DependencyInjection;

public sealed class TenantAwareProviderServiceExtensionsTests
{
    [Fact]
    public void RegistersAllTenantAwareProviderFacades()
    {
        var services = CreateServices();

        services.AddLariTenantAwareProviderServices();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<TenantAwareChatClientProvider>(provider.GetRequiredService<IChatClientProvider>());
        Assert.IsType<TenantAwareImageGenerationClientProvider>(
            provider.GetRequiredService<IImageGenerationClientProvider>());
        Assert.IsType<TenantAwareVideoGenerationClientProvider>(
            provider.GetRequiredService<IVideoGenerationClientProvider>());
        Assert.IsType<TenantAwareSpeechSynthesisClientProvider>(
            provider.GetRequiredService<ISpeechSynthesisClientProvider>());
        Assert.IsType<TenantAwareVoiceDesignClientProvider>(
            provider.GetRequiredService<IVoiceDesignClientProvider>());
        Assert.IsType<TenantAwareTalkingAvatarGenerationClientProvider>(
            provider.GetRequiredService<ITalkingAvatarGenerationClientProvider>());
        Assert.IsType<TenantAwareEmbeddingGeneratorProvider>(provider.GetRequiredService<IEmbeddingGeneratorProvider>());
    }

    [Fact]
    public void PreservesHostOverridesAndIsIdempotent()
    {
        var chat = Mock.Of<IChatClientProvider>();
        var image = Mock.Of<IImageGenerationClientProvider>();
        var video = Mock.Of<IVideoGenerationClientProvider>();
        var speech = Mock.Of<ISpeechSynthesisClientProvider>();
        var voiceDesign = Mock.Of<IVoiceDesignClientProvider>();
        var avatar = Mock.Of<ITalkingAvatarGenerationClientProvider>();
        var embedding = Mock.Of<IEmbeddingGeneratorProvider>();
        var services = CreateServices();
        services.AddSingleton<IChatClientProvider>(chat);
        services.AddSingleton<IImageGenerationClientProvider>(image);
        services.AddSingleton<IVideoGenerationClientProvider>(video);
        services.AddSingleton<ISpeechSynthesisClientProvider>(speech);
        services.AddSingleton<IVoiceDesignClientProvider>(voiceDesign);
        services.AddSingleton<ITalkingAvatarGenerationClientProvider>(avatar);
        services.AddSingleton<IEmbeddingGeneratorProvider>(embedding);

        services.AddLariTenantAwareProviderServices();
        services.AddLariTenantAwareProviderServices();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IChatClientProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IImageGenerationClientProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IVideoGenerationClientProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ISpeechSynthesisClientProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IVoiceDesignClientProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ITalkingAvatarGenerationClientProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEmbeddingGeneratorProvider));
        using var provider = services.BuildServiceProvider();
        Assert.Same(chat, provider.GetRequiredService<IChatClientProvider>());
        Assert.Same(image, provider.GetRequiredService<IImageGenerationClientProvider>());
        Assert.Same(video, provider.GetRequiredService<IVideoGenerationClientProvider>());
        Assert.Same(speech, provider.GetRequiredService<ISpeechSynthesisClientProvider>());
        Assert.Same(voiceDesign, provider.GetRequiredService<IVoiceDesignClientProvider>());
        Assert.Same(avatar, provider.GetRequiredService<ITalkingAvatarGenerationClientProvider>());
        Assert.Same(embedding, provider.GetRequiredService<IEmbeddingGeneratorProvider>());
    }

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(Mock.Of<IModuleEnablementStore>());
        services.AddSingleton(Mock.Of<IModuleConfigStore>());
        services.AddSingleton(Mock.Of<ISecretEncryptionService>());
        services.AddSingleton(Mock.Of<IModuleRegistry>());
        services.AddSingleton(Mock.Of<IEmbeddingGenerator<string, Embedding<float>>>());
        return services;
    }
}
