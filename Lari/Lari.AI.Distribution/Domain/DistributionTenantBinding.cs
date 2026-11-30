namespace Lari.AI.Distribution.Domain;

/// <summary>
/// Tenant-scoped, admin-editable assignment of a (tenant, capability) pair
/// to a named <see cref="DistributionTarget"/>.
/// </summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="Capability">The capability.</param>
/// <param name="TargetName">The name of the target that serves the tenant for the capability.</param>
/// <param name="UpdatedAt">When the binding was last changed.</param>
/// <param name="UpdatedBy">Who last changed the binding.</param>
public sealed record DistributionTenantBinding(
    string TenantId,
    string Capability,
    string TargetName,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);
