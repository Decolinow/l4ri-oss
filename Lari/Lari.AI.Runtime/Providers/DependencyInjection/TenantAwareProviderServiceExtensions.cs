using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the tenant-aware runtime facades over provider adapters selected by a host.
/// </summary>
public static class TenantAwareProviderServiceExtensions
{
    /// <summary>
    /// Adds the shared chat, image, video, speech synthesis, transcription, voice design, voice cloning, talking avatar, and embedding provider facades.
    /// Concrete factories, module settings, stores, and encryption remain host-provided.
    /// </summary>
    public static IServiceCollection AddLariTenantAwareProviderServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IChatClientProvider>(provider =>
            new TenantAwareChatClientProvider(
                new DefaultChatClientProvider(),
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<IChatClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>()));

        services.TryAddSingleton<IImageGenerationClientProvider>(provider =>
            new TenantAwareImageGenerationClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<IImageGenerationClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>(),
                GenerationCapture(provider),
                provider.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Providers.GenerationCostRecording")));

        services.TryAddSingleton<IVideoGenerationClientProvider>(provider =>
            new TenantAwareVideoGenerationClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<IVideoGenerationClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>(),
                GenerationCapture(provider),
                provider.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Providers.GenerationCostRecording")));

        services.TryAddSingleton<ISpeechSynthesisClientProvider>(provider =>
            new TenantAwareSpeechSynthesisClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<ISpeechSynthesisClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>(),
                GenerationCapture(provider),
                provider.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Providers.GenerationCostRecording")));

        services.TryAddSingleton<ITranscriptionClientProvider>(provider =>
            new TenantAwareTranscriptionClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<ITranscriptionClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>(),
                GenerationCapture(provider),
                provider.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Providers.GenerationCostRecording")));

        services.TryAddSingleton<IVoiceDesignClientProvider>(provider =>
            new TenantAwareVoiceDesignClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<IVoiceDesignClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>()));

        services.TryAddSingleton<IVoiceCloningClientProvider>(provider =>
            new TenantAwareVoiceCloningClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<IVoiceCloningClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>()));

        services.TryAddSingleton<ITalkingAvatarGenerationClientProvider>(provider =>
            new TenantAwareTalkingAvatarGenerationClientProvider(
                provider.GetRequiredService<IModuleEnablementStore>(),
                provider.GetServices<ITalkingAvatarGenerationClientFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>(),
                GenerationCapture(provider),
                provider.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Providers.GenerationCostRecording")));

        services.TryAddSingleton<IEmbeddingGeneratorProvider>(provider =>
            new TenantAwareEmbeddingGeneratorProvider(
                provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                provider.GetServices<IEmbeddingGeneratorFactory>(),
                provider.GetService<IModuleEnablementStore>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IConfiguration>(),
                provider.GetService<ModuleResolutionCacheOptions>()?.Ttl,
                provider.GetService<TimeProvider>(),
                provider.GetService<ModuleResolutionCacheOptions>()?.RetireGrace,
                provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Modules.TenantModuleResolution")));

        return services;
    }

    /// <summary>
    /// The recorder the image, video, speech and avatar providers wrap their clients with: none when the host registered no
    /// generation cost tracking or turned recording off (<c>Lari:Billing:RecordGenerationUsage=false</c>), so the clients are then
    /// handed out undecorated and cost nothing extra.
    /// </summary>
    private static IGenerationUsageCapture? GenerationCapture(IServiceProvider provider)
        => provider.GetService<BillingOptions>()?.RecordGenerationUsage is false
            ? null
            : provider.GetService<IGenerationUsageCapture>();
}
