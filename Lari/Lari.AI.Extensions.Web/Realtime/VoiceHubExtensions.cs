using Lari.AI.Runtime.Voice;
using Lari.AI.Api.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration and mapping of the conversation mode hub.</summary>
public static class VoiceHubExtensions
{
    /// <summary>
    /// Registers conversation mode behind the voice hub. Call it with <c>AddLariRunHub</c>, <c>AddLariVoiceInput</c> and
    /// <c>AddLariVoiceReply</c>.
    /// </summary>
    public static IServiceCollection AddLariVoiceConversation(this IServiceCollection services)
        => services.AddLariVoiceConversationRuntime();

    /// <summary>Maps the voice hub. Without <see cref="AddLariVoiceConversation"/> its calls answer <c>voice_not_configured</c>.</summary>
    public static IEndpointRouteBuilder MapLariVoiceHub(this IEndpointRouteBuilder endpoints, string pattern = "/hubs/lari/voice")
    {
        endpoints.MapHub<VoiceHub>(pattern);
        return endpoints;
    }
}
