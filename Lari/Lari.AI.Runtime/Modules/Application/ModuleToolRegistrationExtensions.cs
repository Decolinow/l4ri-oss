using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>Registers the module tool registrar.</summary>
public static class ModuleToolRegistrationExtensions
{
    /// <summary>Adds the module tool registrar to the services.</summary>
    public static IServiceCollection AddModuleToolRegistrar(this IServiceCollection services)
    {
        services.AddSingleton<ModuleToolRegistrar>();
        return services;
    }
}
