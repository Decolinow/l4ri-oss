namespace Lari.AI.Distribution.Contracts;

/// <summary>
/// Short-lived, HMAC-signed proof that a call really is for
/// <see cref="TenantId"/> — signed with the resolved
/// <see cref="Domain.DistributionTarget.ServiceToken"/>, not a bare
/// tenant_id field trusted at face value, since one target may legitimately
/// serve several tenants. The claim is also bound to
/// <see cref="TargetName"/>, so a claim minted for one target is rejected by
/// another even when both share a service token.
/// </summary>
/// <param name="TenantId">The tenant the call is for.</param>
/// <param name="Capability">The capability of the call.</param>
/// <param name="Operation">The operation of the call.</param>
/// <param name="TargetName">The target the claim is bound to.</param>
/// <param name="ExpiresAt">When the claim stops being valid.</param>
/// <param name="Nonce">Random one-time value; each verified claim may be presented once per target.</param>
/// <param name="Signature">Upper-case hex HMAC-SHA256 of <see cref="SigningPayload"/> keyed with the target's service token; empty before signing.</param>
public sealed record TenantClaim(
    string TenantId,
    string Capability,
    string Operation,
    string TargetName,
    DateTimeOffset ExpiresAt,
    string Nonce,
    string Signature)
{
    /// <summary>
    /// The exact byte sequence signed/verified — every field except
    /// <see cref="Signature"/> itself, pipe-joined in a fixed order.
    /// </summary>
    public string SigningPayload()
        => $"{TenantId}|{Capability}|{Operation}|{TargetName}|{ExpiresAt:O}|{Nonce}";
}
