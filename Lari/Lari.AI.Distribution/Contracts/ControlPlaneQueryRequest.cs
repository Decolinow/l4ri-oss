namespace Lari.AI.Distribution.Contracts;

/// <summary>
/// Module → control plane read-only query envelope. <see cref="TargetName"/>
/// is the calling worker's own target identity — the control plane may
/// serve several targets, so it needs this to know which
/// <see cref="Domain.DistributionTarget.ServiceToken"/> to verify
/// <see cref="Claim"/> against.
/// </summary>
/// <param name="TenantId">The tenant the query is for.</param>
/// <param name="Capability">The capability whose handler answers the query.</param>
/// <param name="TargetName">The calling worker's own target name.</param>
/// <param name="QueryName">The capability-specific name of the query.</param>
/// <param name="Claim">The signed tenant claim, signed with the calling target's service token.</param>
/// <param name="Parameters">Query parameters by name.</param>
public sealed record ControlPlaneQueryRequest(
    string TenantId,
    string Capability,
    string TargetName,
    string QueryName,
    TenantClaim Claim,
    IReadOnlyDictionary<string, string> Parameters);
