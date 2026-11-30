using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Application;

/// <summary>
/// A tenant's binding (or a capability's default) names a
/// <see cref="Domain.DistributionTarget"/> that isn't registered — never a
/// silent fallback to some other target.
/// </summary>
public sealed class DistributionTargetNotFoundException(string capability, string targetName)
    : DistributionException(
        DistributionErrorCode.TargetNotFound,
        $"No distribution target named '{targetName}' is registered for capability '{capability}'.")
{
    /// <summary>The capability the call was addressed to.</summary>
    public string Capability { get; } = capability;
    /// <summary>The name of the target that is not registered.</summary>
    public string TargetName { get; } = targetName;
}
