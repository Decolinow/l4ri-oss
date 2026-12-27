using Lari.AI.Runtime.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web;

/// <summary>One registration for all of voice.</summary>
public static class VoiceWebExtensions
{
    /// <summary>
    /// Registers voice input, spoken replies and conversation mode. The host also registers the run hub, the tenant-aware
    /// providers and at least one speech engine (for example <c>AddLocalSpeech</c>), and before this the user media store when
    /// recorded audio is to be kept. The voice hub is mapped by <c>MapLariWebApiEndpoints</c>.
    /// </summary>
    public static IServiceCollection AddLariVoice(this IServiceCollection services)
    {
        services.AddLariVoiceInput();
        services.AddLariVoiceReply();
        return services.AddLariVoiceConversation();
    }
}
