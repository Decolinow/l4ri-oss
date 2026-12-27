using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// Wraps <see cref="IModuleEnablementStore"/> and dispatches every matching
/// <see cref="IModuleActivationHandler"/> after a genuine enablement
/// transition, so a module can seed tenant-scoped data (agents, tools, ...)
/// the moment it is enabled — a hook that lets hosts attach tenant-scoped
/// initialization to a module's enablement transition.
/// Callers that need to mutate <see cref="IModuleEnablementStore"/> should
/// prefer this service over calling the store directly, so activation
/// handlers are never silently skipped.
/// </summary>
public interface IModuleActivationService
{
    /// <summary>
    /// Persists the tenant's enablement for <paramref name="moduleName"/>
    /// and, only on a disabled→enabled or enabled→disabled transition,
    /// invokes every <see cref="IModuleActivationHandler"/> registered for
    /// that module. Re-saving the same state is a no-op for handlers.
    /// </summary>
    Task SetEnabledAsync(
        string tenantId,
        string moduleName,
        bool isEnabled,
        string updatedBy,
        CancellationToken cancellationToken);

    /// <summary>
    /// Unconditionally re-runs <see cref="IModuleActivationHandler.OnEnabledAsync"/>
    /// for every handler registered for <paramref name="moduleName"/>,
    /// without touching the stored enablement state. Used to recover a
    /// tenant whose activation partially failed (a handler threw after the
    /// enablement record was already written) without a disable/enable
    /// round trip, which the transition-only dispatch in
    /// <see cref="SetEnabledAsync"/> would otherwise treat as a no-op.
    /// </summary>
    Task ReplayActivationAsync(string tenantId, string moduleName, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the handlers of <paramref name="moduleName"/> that one of its parameters was saved
    /// (<see cref="IModuleActivationHandler.OnConfigurationChangedAsync"/>). The caller checks that the module is enabled. A handler
    /// that fails is logged and does not stop the others: the value is already stored. The default does nothing.
    /// </summary>
    Task NotifyConfigurationChangedAsync(string tenantId, string moduleName, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Runs the activation handlers of a module when it is enabled for a tenant.</summary>
public sealed class ModuleActivationService(
    IModuleEnablementStore enablementStore,
    IEnumerable<IModuleActivationHandler> handlers,
    ILogger<ModuleActivationService> logger) : IModuleActivationService
{
    /// <inheritdoc />
    public async Task SetEnabledAsync(
        string tenantId,
        string moduleName,
        bool isEnabled,
        string updatedBy,
        CancellationToken cancellationToken)
    {
        var wasEnabled = (await enablementStore.GetAsync(tenantId, moduleName, cancellationToken)).IsEnabled;

        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord(tenantId, moduleName, isEnabled, DateTimeOffset.UtcNow, updatedBy),
            cancellationToken);

        if (isEnabled && !wasEnabled)
        {
            await DispatchAsync(tenantId, moduleName, enabled: true, cancellationToken);
        }
        else if (!isEnabled && wasEnabled)
        {
            await DispatchAsync(tenantId, moduleName, enabled: false, cancellationToken);
        }
    }

    /// <inheritdoc />
    public Task ReplayActivationAsync(string tenantId, string moduleName, CancellationToken cancellationToken)
        => DispatchAsync(tenantId, moduleName, enabled: true, cancellationToken);

    /// <inheritdoc />
    public async Task NotifyConfigurationChangedAsync(string tenantId, string moduleName, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Where(h => h.ModuleName.Equals(moduleName, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                await handler.OnConfigurationChangedAsync(tenantId, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "A configuration change handler of module {Module} failed for tenant {Tenant}", moduleName, tenantId);
            }
        }
    }

    private async Task DispatchAsync(string tenantId, string moduleName, bool enabled, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Where(h => h.ModuleName.Equals(moduleName, StringComparison.OrdinalIgnoreCase)))
        {
            logger.LogInformation(
                "Running {Transition} activation handler for module {Module}, tenant {Tenant}",
                enabled ? "enable" : "disable", moduleName, tenantId);

            if (enabled)
            {
                await handler.OnEnabledAsync(tenantId, cancellationToken);
            }
            else
            {
                await handler.OnDisabledAsync(tenantId, cancellationToken);
            }
        }
    }
}
