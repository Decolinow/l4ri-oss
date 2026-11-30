namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// A single per-tenant configuration value for a module parameter.
/// Secret values are encrypted at rest by the store implementation
/// and masked on read by the API layer.
/// </summary>
public sealed record ModuleConfigValue(
    string TenantId,
    string ModuleName,
    string ParameterName,
    string Value,
    bool IsSecret,
    DateTimeOffset UpdatedAt,
    string UpdatedBy)
{
    /// <summary>Creates an empty, non-secret value updated by <c>system</c> at the current time.</summary>
    public static ModuleConfigValue CreateDefault(string tenantId, string moduleName, string parameterName)
        => new(
            tenantId,
            moduleName,
            parameterName,
            Value: string.Empty,
            IsSecret: false,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "system");
}
