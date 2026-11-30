using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>Registers the module activation service.</summary>
public static class ModuleActivationServiceExtensions
{
    /// <summary>Adds the module activation service to the services.</summary>
    public static IServiceCollection AddModuleActivationService(this IServiceCollection services)
    {
        services.AddSingleton<IModuleActivationService, ModuleActivationService>();
        return services;
    }
}
