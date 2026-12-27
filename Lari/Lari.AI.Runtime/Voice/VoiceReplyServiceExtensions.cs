using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Voice;

/// <summary>Registration of spoken replies.</summary>
public static class VoiceReplyServiceExtensions
{
    /// <summary>
    /// Registers <see cref="IVoiceReplyService"/>. It needs an <see cref="ISpeechSynthesisClientProvider"/>; without an
    /// <see cref="IVoiceSettingsStore"/> the default preferences, limits and engines apply.
    /// </summary>
    public static IServiceCollection AddLariVoiceReply(this IServiceCollection services)
    {
        services.TryAddSingleton<IVoiceActivityStore, InMemoryVoiceActivityStore>();
        services.TryAddSingleton<IVoiceReplyService>(provider => new VoiceReplyService(
            provider.GetRequiredService<ISpeechSynthesisClientProvider>(),
            provider.GetService<IVoiceSettingsStore>(),
            provider.GetService<ISecurityAuditStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<VoiceReplyService>>(),
            provider.GetRequiredService<IVoiceActivityStore>()));
        return services;
    }
}
