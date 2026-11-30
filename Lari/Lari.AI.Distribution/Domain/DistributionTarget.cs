namespace Lari.AI.Distribution.Domain;

/// <summary>
/// A named, capability-scoped worker pool entry — host-defined only, never
/// created or edited by a tenant admin (it carries a real network address
/// and credential).
/// </summary>
/// <param name="Name">The target's name, unique per capability.</param>
/// <param name="Capability">The capability the target serves.</param>
/// <param name="Endpoint">The worker's network address.</param>
/// <param name="AuthMode">How the channel to the worker is authenticated.</param>
/// <param name="ServiceToken">The shared secret used to sign tenant claims for this target.</param>
/// <param name="IsDefault">Whether the target is the default for its capability (at most one per capability).</param>
/// <param name="CallTimeout">Longest time a call to the target may take.</param>
public sealed record DistributionTarget(
    string Name,
    string Capability,
    Uri Endpoint,
    DistributionAuthMode AuthMode,
    string ServiceToken,
    bool IsDefault,
    TimeSpan CallTimeout);
