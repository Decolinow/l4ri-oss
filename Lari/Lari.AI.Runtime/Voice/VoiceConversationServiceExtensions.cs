using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Voice;

/// <summary>Registration of conversation mode.</summary>
public static class VoiceConversationServiceExtensions
{
    /// <summary>
    /// Registers conversation mode. Voice input, spoken replies and the run stores must be registered too. Utterances are
    /// streamed to the engine when a streaming transcription factory is registered, and transcribed whole otherwise.
    /// </summary>
    public static IServiceCollection AddLariVoiceConversationRuntime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IStreamingTranscriptionClientProvider>(provider => new TenantStreamingTranscriptionClientProvider(
            provider.GetRequiredService<IModuleEnablementStore>(),
            provider.GetServices<IStreamingTranscriptionClientFactory>(),
            provider.GetService<IModuleConfigStore>(),
            provider.GetService<ISecretEncryptionService>(),
            provider.GetService<IModuleRegistry>(),
            provider.GetService<IConfiguration>()));
        services.TryAddSingleton(provider => new VoiceConversationRegistry(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetService<ILogger<VoiceConversationRegistry>>()));
        return services;
    }
}
