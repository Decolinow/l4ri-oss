using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Voice;

/// <summary>Registers audio input: from a recording to the text of a message.</summary>
public static class VoiceInputServiceExtensions
{
    /// <summary>
    /// Registers <see cref="IVoiceInputService"/> with process-local stores a durable adapter replaces. ffmpeg is taken from
    /// <c>Lari:Voice:FfmpegPath</c>, else from the search path. The tenant transcription providers must be registered too.
    /// </summary>
    public static IServiceCollection AddLariVoiceInputRuntime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IVoiceSettingsStore, InMemoryVoiceSettingsStore>();
        services.TryAddSingleton<IVoiceActivityStore, InMemoryVoiceActivityStore>();
        services.TryAddSingleton<IVoiceAudioConverter>(provider =>
            provider.GetService<IConfiguration>()?["Lari:Voice:FfmpegPath"] is { Length: > 0 } path
                ? new FfmpegVoiceAudioConverter(path)
                : new FfmpegVoiceAudioConverter());
        services.TryAddSingleton<IVoiceInputService>(provider => new VoiceInputService(
            provider.GetRequiredService<IVoiceSettingsStore>(),
            provider.GetRequiredService<IVoiceActivityStore>(),
            provider.GetRequiredService<IVoiceAudioConverter>(),
            provider.GetRequiredService<ITranscriptionClientProvider>(),
            provider.GetService<IVoiceAudioArchive>(),
            provider.GetService<ISecurityAuditStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<VoiceInputService>>()));
        return services;
    }
}
