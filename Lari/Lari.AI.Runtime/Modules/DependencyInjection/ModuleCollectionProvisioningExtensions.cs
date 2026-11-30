using Lari.AI.Runtime.Modules.Application;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the host-side lifecycle that provisions module collections.</summary>
public static class ModuleCollectionProvisioningExtensions
{
    /// <summary>
    /// Starts the shared module collection provisioning worker. Hosts should call this only
    /// after registering a persistent <see cref="Lari.AI.Core.Modules.Ports.IModuleCollectionProvisioner"/>.
    /// </summary>
    public static IServiceCollection AddLariModuleCollectionProvisioningWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHostedService<ModuleCollectionProvisioningService>();
        return services;
    }
}
