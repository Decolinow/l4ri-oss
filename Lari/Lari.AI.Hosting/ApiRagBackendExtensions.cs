using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Hosting;

/// <summary>Start-up enablement of the retrieval backends a host configured (Qdrant and Neo4j).</summary>
public static class ApiRagBackendExtensions
{
    private const string QdrantModuleName = "qdrant";
    private const string Neo4jModuleName = "neo4j";

    /// <summary>
    /// Enables the backends the host configured (<c>Modules:qdrant:Host</c> or <c>ConnectionStrings:Qdrant</c>, and
    /// <c>Modules:neo4j:Uri</c>) for the bootstrap tenant,
    /// so retrieval works after the first start without an extra administrator step. A backend is enabled only when its module
    /// is registered. An existing record, enabled or disabled, is an administrator decision and is never overwritten, and an
    /// explicit <c>Modules:{id}:Enabled=false</c> wins over a configured endpoint. Other tenants enable the modules themselves.
    /// Call it after the host bootstrap created the tenant.
    /// </summary>
    /// <param name="services">The built service provider.</param>
    /// <param name="configuration">The host configuration.</param>
    /// <param name="tenantId">The bootstrap tenant (default <c>default</c>).</param>
    /// <param name="cancellationToken">Cancels the enablement.</param>
    /// <returns>A task that completes when the configured backends are enabled.</returns>
    /// <exception cref="ArgumentException">A <c>Modules:{id}:Enabled</c> value is not true or false.</exception>
    public static async Task EnableLariApiConfiguredRagBackendsAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        string tenantId = "default",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var registry = services.GetRequiredService<IModuleRegistry>();
        var enablementStore = services.GetRequiredService<IModuleEnablementStore>();
        var activationService = services.GetRequiredService<IModuleActivationService>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Hosting.RagBackends");

        var configured = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuration["Modules:qdrant:Host"])
            || !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Qdrant")))
        {
            configured.Add(QdrantModuleName);
        }

        if (!string.IsNullOrWhiteSpace(configuration["Modules:neo4j:Uri"]))
        {
            configured.Add(Neo4jModuleName);
        }

        if (configured.Count == 0)
        {
            return;
        }

        var existing = await enablementStore.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var registered = registry.ListRegistered();
        foreach (var moduleName in configured)
        {
            if (!registered.Any(module => module.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase))
                || existing.Any(record => record.ModuleName.Equals(moduleName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // The operator's explicit Modules:{id}:Enabled=false wins whether or not Lari:Modules:SeedDefaults is on: a configured
            // endpoint says the backend exists, not that this tenant must use it.
            if (ReadOptionalBool(configuration, $"Modules:{moduleName}:Enabled") == false)
            {
                logger?.LogInformation(
                    "Configured retrieval backend {ModuleName} was not enabled for bootstrap tenant {TenantId}: Modules:{ModuleName}:Enabled is false.",
                    moduleName,
                    tenantId,
                    moduleName);
                continue;
            }

            await activationService.SetEnabledAsync(
                tenantId, moduleName, isEnabled: true, updatedBy: "system", cancellationToken).ConfigureAwait(false);
            logger?.LogInformation(
                "Enabled configured retrieval backend {ModuleName} for bootstrap tenant {TenantId}",
                moduleName,
                tenantId);
        }
    }

    private static bool? ReadOptionalBool(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return bool.TryParse(value.Trim(), out var parsed)
            ? parsed
            : throw new ArgumentException($"{key} must be true or false.");
    }
}
