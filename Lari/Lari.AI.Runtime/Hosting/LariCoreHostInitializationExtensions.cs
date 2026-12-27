using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Plans.Tools;
using Lari.AI.Runtime.Tools.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Hosting;

/// <summary>
/// Initializes the reusable post-build portion of a Lari host. Hosts provide
/// persistence adapters and module registrations before calling these methods.
/// </summary>
public static class LariCoreHostInitializationExtensions
{
    /// <summary>
    /// Registers core tools, gives the edition a point to add its tools, discovers
    /// module-provided tools, bootstraps the host-selected tenant, and optionally
    /// ensures the shared DefaultAgent exists.
    /// </summary>
    /// <remarks>
    /// The order is part of the host contract: edition tools are registered after
    /// core tools and before <see cref="ModuleToolRegistrar"/> discovers module
    /// tools. Module enablement and activation handlers run after all tools exist.
    /// </remarks>
    public static async Task InitializeLariCoreHostAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        Func<IServiceProvider, CancellationToken, Task>? registerEditionToolsAsync = null,
        DefaultAgentOptions? defaultAgentOptions = null,
        string bootstrapTenantId = "default",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(bootstrapTenantId);

        // Access data from before access profiles is not migrated: refuse to run on it (or log a critical warning when it is allowed).
        await LegacyAccessDataGuard.EnsureNoneAsync(services, configuration, cancellationToken).ConfigureAwait(false);

        await services.RegisterLariCoreAgentToolsAsync(cancellationToken).ConfigureAwait(false);

        // A host that registered a plan store also offers the plan tools.
        if (services.GetService<Lari.AI.Core.Plans.Ports.IWorkPlanStore>() is not null)
        {
            await services.RegisterLariPlanToolsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (registerEditionToolsAsync is not null)
        {
            await registerEditionToolsAsync(services, cancellationToken).ConfigureAwait(false);
        }

        await services
            .GetRequiredService<ModuleToolRegistrar>()
            .RegisterAllAsync(cancellationToken)
            .ConfigureAwait(false);

        await services.BootstrapLariHostModulesAsync(
            configuration,
            bootstrapTenantId,
            cancellationToken).ConfigureAwait(false);

        if (defaultAgentOptions is not null)
        {
            await services.EnsureLariDefaultAgentAsync(
                defaultAgentOptions,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Replays incomplete activation for already-enabled modules and enables
    /// newly wired modules for the bootstrap tenant only when every required
    /// parameter is explicitly present in host configuration.
    /// </summary>
    /// <remarks>
    /// Existing enablement records are treated as an administrator decision and
    /// are never overwritten. Replay repairs enabled modules with activation
    /// handlers without changing the stored decision.
    /// </remarks>
    public static async Task BootstrapLariHostModulesAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        string tenantId = "default",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var moduleRegistry = services.GetRequiredService<IModuleRegistry>();
        var enablementStore = services.GetRequiredService<IModuleEnablementStore>();
        var activationService = services.GetRequiredService<IModuleActivationService>();
        var activationHandlers = services.GetServices<IModuleActivationHandler>()
            .Select(handler => handler.ModuleName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingRecords = await enablementStore
            .ListAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        var existingByName = existingRecords.ToDictionary(
            record => record.ModuleName,
            StringComparer.OrdinalIgnoreCase);
        var logger = services.GetService<ILoggerFactory>()?
            .CreateLogger("Lari.AI.Runtime.Modules.Bootstrap");

        foreach (var module in moduleRegistry.ListRegistered())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (existingByName.TryGetValue(module.Name, out var existing))
            {
                if (existing.IsEnabled && activationHandlers.Contains(module.Name))
                {
                    await activationService.ReplayActivationAsync(
                        tenantId,
                        module.Name,
                        cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            if (!ModuleParameterResolver.AllRequiredParametersHostConfigured(module, configuration))
            {
                continue;
            }

            await activationService.SetEnabledAsync(
                tenantId,
                module.Name,
                isEnabled: true,
                updatedBy: "system",
                cancellationToken).ConfigureAwait(false);
            logger?.LogInformation(
                "Auto-enabled module {ModuleName} for bootstrap tenant {TenantId}: all required parameters are configured by the host",
                module.Name,
                tenantId);
        }
    }
}
