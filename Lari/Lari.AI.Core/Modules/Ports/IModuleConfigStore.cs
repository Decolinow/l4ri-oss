using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>
/// Tenant-scoped configuration store for module parameters.
/// Mirrors the shape of <see cref="IModuleEnablementStore"/> but for
/// configuration key/value pairs rather than enablement flags.
/// </summary>
public interface IModuleConfigStore
{
    /// <summary>Returns the value of the parameter, or <c>null</c> when none is stored.</summary>
    ValueTask<ModuleConfigValue?> GetAsync(
        string tenantId,
        string moduleName,
        string parameterName,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the stored parameter values of the module.</summary>
    ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a value.</summary>
    ValueTask UpsertAsync(
        ModuleConfigValue value,
        CancellationToken cancellationToken = default);
}
