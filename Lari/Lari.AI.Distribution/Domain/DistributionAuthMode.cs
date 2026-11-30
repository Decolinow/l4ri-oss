namespace Lari.AI.Distribution.Domain;

/// <summary>
/// Channel-level (layer 1) authentication mode between a control plane and
/// a module-plane worker for one <see cref="DistributionTarget"/>.
/// </summary>
public enum DistributionAuthMode
{
    /// <summary>Authenticate the channel with the target's shared service token.</summary>
    ServiceToken,
    /// <summary>Authenticate the channel with mutual TLS (client certificate).</summary>
    Mtls,
}
