using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Application;

/// <summary>
/// A QueryControlPlane call claims a tenant that isn't bound to the
/// calling target for that capability — the reverse tenant/target
/// cross-check failed.
/// </summary>
public sealed class DistributionTenantNotBoundException(string tenantId, string targetName, string capability)
    : DistributionException(
        DistributionErrorCode.TenantNotBound,
        $"Tenant '{tenantId}' is not bound to target '{targetName}' for capability '{capability}'.")
{
    /// <summary>The tenant that the call claimed.</summary>
    public string TenantId { get; } = tenantId;
    /// <summary>The name of the target that made the call.</summary>
    public string TargetName { get; } = targetName;
    /// <summary>The capability of the call.</summary>
    public string Capability { get; } = capability;
}
