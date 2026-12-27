using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>
/// Runs tenant-scoped setup/teardown when a module's per-tenant enablement
/// (<see cref="IModuleEnablementStore"/>) flips, e.g. seeding default
/// <c>AgentDefinition</c>s the moment a tenant enables a module that ships
/// its own agents.
/// Registered per module — <see cref="ModuleName"/> must match a wired
/// <c>ModuleDescriptor.Name</c> — and dispatched by
/// <c>Lari.AI.Runtime.Modules.Application.ModuleActivationService</c>.
/// </summary>
public interface IModuleActivationHandler
{
    /// <summary>The <c>ModuleDescriptor.Name</c> this handler reacts to.</summary>
    string ModuleName { get; }

    /// <summary>
    /// Called after a tenant's enablement for <see cref="ModuleName"/>
    /// transitions from disabled to enabled. Must be idempotent: it may run
    /// more than once for the same tenant (e.g. a replayed activation after
    /// a prior failure), so it must never duplicate or clobber data a tenant
    /// admin may have already customized.
    /// </summary>
    Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the library defaults for the tenant-scoped agents owned by this
    /// module. The definitions are used only for inspection and explicit reset;
    /// activation must continue to preserve tenant customizations.
    /// </summary>
    IReadOnlyList<AgentDefinition> GetDefaultAgents(string tenantId)
        => Array.Empty<AgentDefinition>();

    /// <summary>
    /// The same as <see cref="GetDefaultAgents"/> for a module whose defaults need a lookup, such as the model of the tenant's
    /// provider. The host calls this one; the default returns <see cref="GetDefaultAgents"/>.
    /// </summary>
    ValueTask<IReadOnlyList<AgentDefinition>> GetDefaultAgentsAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(GetDefaultAgents(tenantId));

    /// <summary>
    /// Called after a parameter of <see cref="ModuleName"/> (a key, an address, a model) is saved while the module is enabled for
    /// the tenant: <see cref="OnEnabledAsync"/> does not run again then. Must be idempotent. The default does nothing.
    /// </summary>
    Task OnConfigurationChangedAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Called after a tenant's enablement for <see cref="ModuleName"/>
    /// transitions from enabled to disabled. Most modules leave tenant data
    /// in place on disable (a soft toggle) — the default no-op reflects
    /// that; override only for a module that needs real cleanup.
    /// </summary>
    Task OnDisabledAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
}
