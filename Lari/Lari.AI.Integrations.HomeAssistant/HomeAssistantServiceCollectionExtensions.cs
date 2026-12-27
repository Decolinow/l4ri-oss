using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.InMemory;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Integrations.HomeAssistant;
using Lari.AI.Runtime.Home;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Home Assistant adapter.</summary>
public static class HomeAssistantServiceCollectionExtensions
{
    /// <summary>
    /// Everything a host needs for the smart home: Home Assistant, the home tools and their policy, the spoken confirmation, and
    /// in-memory stores where no persistence package registered one. The host still provides the secret encryption, calls
    /// <c>RegisterLariHomeToolsAsync</c> at start, and registers its own <see cref="IHomeActorResolver"/> before this to know who
    /// is an adult; without it everyone is a guest.
    /// </summary>
    public static IServiceCollection AddLariSmartHome(this IServiceCollection services, Action<HomeAssistantOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IHomeConnectionStore, InMemoryHomeConnectionStore>();
        services.TryAddSingleton<IHomeEntityGrantStore, InMemoryHomeEntityGrantStore>();
        services.TryAddSingleton<IHomeLimitsStore, InMemoryHomeLimitsStore>();
        services.TryAddSingleton<IHomeAuditStore, InMemoryHomeAuditStore>();
        services.TryAddSingleton<IHomeAuditSink>(provider => provider.GetRequiredService<IHomeAuditStore>());
        services.AddHomeAssistant(configure);
        return services.AddLariHomeRuntime();
    }

    /// <summary>Adds Home Assistant as the home of the host. The host registers the connection store and the secret encryption.</summary>
    public static IServiceCollection AddHomeAssistant(this IServiceCollection services, Action<HomeAssistantOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions();
        if (configure is not null) services.Configure(configure);
        services.AddSingleton(provider => new HomeAssistantClient(
            provider.GetRequiredService<IHomeConnectionStore>(),
            provider.GetRequiredService<ISecretEncryptionService>(),
            provider.GetRequiredService<IOptions<HomeAssistantOptions>>(),
            provider.GetRequiredService<IOptions<HomeOptions>>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<HomeAssistantClient>>()));
        services.AddSingleton<IHomeAutomationClient>(provider => provider.GetRequiredService<HomeAssistantClient>());
        services.AddSingleton<IHostedService, HomeAssistantHealthService>();
        return services;
    }
}
