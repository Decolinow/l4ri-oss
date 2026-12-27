using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Voice;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Extensions.Web;

/// <summary>Registers what the voice input routes need.</summary>
public static class VoiceInputWebExtensions
{
    /// <summary>
    /// Registers audio input. Recorded audio is kept in the user media store when the host registered one before this call;
    /// without it the audio is transcribed and not kept.
    /// </summary>
    public static IServiceCollection AddLariVoiceInput(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddLariVoiceInputRuntime();
        if (services.Any(service => service.ServiceType == typeof(IUserMediaStore)))
        {
            services.TryAddSingleton<IVoiceAudioArchive, UserMediaVoiceAudioArchive>();
        }

        return services;
    }
}
