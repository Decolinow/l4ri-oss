using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Configuration;

/// <summary>
/// Global settings that govern tenant resolution. Unlike <see cref="LariSystemSettings"/>,
/// this record is not scoped to a tenant.
/// </summary>
public sealed record GlobalSystemSettings(
    TenantMode TenantMode,
    string FirstTenantId,
    long Version,
    DateTimeOffset UpdatedAt,
    string UpdatedBy)
{
    /// <summary>
    /// Builds the settings of a fresh installation, whose first tenant is <paramref name="firstTenantId"/>.
    /// </summary>
    public static GlobalSystemSettings CreateDefault(string firstTenantId = "default")
        => new(
            TenantMode.SingleTenant,
            NormalizeTenantId(firstTenantId),
            // Version zero means that the first tenant has not been persisted
            // yet. The bootstrap flow may initialize FirstTenantId exactly once.
            Version: 0,
            DateTimeOffset.UtcNow,
            "system");

    private static string NormalizeTenantId(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? "default"
            : tenantId.Trim().ToLowerInvariant();
}
