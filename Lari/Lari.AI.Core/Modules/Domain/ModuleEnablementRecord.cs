namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// Per-tenant preference for whether a wired <see cref="ModuleDescriptor"/> is
/// available to that tenant. A tenant that has never touched this setting has
/// no stored record — stores return <see cref="CreateDefault"/> (disabled) in
/// that case, so every tenant starts with every module turned off until an
/// administrator opts in.
/// </summary>
public sealed record ModuleEnablementRecord(
    string TenantId,
    string ModuleName,
    bool IsEnabled,
    DateTimeOffset UpdatedAt,
    string UpdatedBy)
{
    /// <summary>
    /// Creates the default record: the module is disabled, updated by <c>system</c> at the current time.
    /// </summary>
    public static ModuleEnablementRecord CreateDefault(string tenantId, string moduleName)
        => new(
            tenantId,
            moduleName,
            IsEnabled: false,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "system");
}
