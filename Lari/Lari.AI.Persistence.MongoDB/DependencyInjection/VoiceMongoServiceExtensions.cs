using Lari.AI.Core.Voice.Ports;
using Lari.AI.Persistence.MongoDB.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Persistence.MongoDB.DependencyInjection;

/// <summary>Registers the MongoDB voice stores.</summary>
public static class VoiceMongoServiceExtensions
{
    /// <summary>Registers the durable voice settings and activity stores.</summary>
    public static IServiceCollection AddLariMongoVoiceStores(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IVoiceSettingsStore, MongoVoiceSettingsStore>();
        services.AddMongoStore<IVoiceActivityStore, MongoVoiceActivityStore>();
        return services;
    }
}
