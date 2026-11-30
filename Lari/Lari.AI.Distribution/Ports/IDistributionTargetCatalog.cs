using Lari.AI.Distribution.Domain;

namespace Lari.AI.Distribution.Ports;

/// <summary>
/// Control-plane side: host-defined worker pool, read-only at runtime
/// (populated from distribution-target-{capability}-{name} module
/// parameters at startup).
/// </summary>
public interface IDistributionTargetCatalog
{
    /// <summary>Looks up a target by capability and name.</summary>
    /// <param name="capability">The capability the target serves.</param>
    /// <param name="targetName">The target's name.</param>
    /// <param name="target">The target when found.</param>
    /// <returns><see langword="true"/> when the target exists.</returns>
    bool TryGet(string capability, string targetName, out DistributionTarget target);

    /// <summary>Gets the target marked as default for a capability.</summary>
    /// <param name="capability">The capability name.</param>
    /// <returns>The default target, or <see langword="null"/> when none is marked.</returns>
    DistributionTarget? GetDefault(string capability);

    /// <summary>Lists the targets that serve a capability.</summary>
    /// <param name="capability">The capability name.</param>
    /// <returns>The targets of that capability (possibly empty).</returns>
    IReadOnlyList<DistributionTarget> List(string capability);
}
