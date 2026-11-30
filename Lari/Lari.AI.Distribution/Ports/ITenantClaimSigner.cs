using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Ports;

/// <summary>
/// Signs/verifies a <see cref="TenantClaim"/> using a resolved target's
/// ServiceToken. Implemented once, shared
/// by both the control-plane client (signs outbound InvokeModule claims)
/// and the module-plane server (verifies inbound claims, and signs
/// outbound QueryControlPlane claims using its own configured target
/// identity).
/// </summary>
public interface ITenantClaimSigner
{
    /// <summary>
    /// Signs a claim bound to <paramref name="targetName"/>: the target the call is
    /// addressed to (control plane to worker) or the calling worker's own target
    /// (worker to control plane).
    /// </summary>
    TenantClaim Sign(string tenantId, string capability, string operation, string targetName, string serviceToken);

    /// <summary>
    /// Verifies expiry, the target-bound signature and one-time use. A claim that
    /// passes the signature check is registered in the configured
    /// <c>IClaimReplayStore</c> under its target name and nonce; a second
    /// presentation is rejected. When a shared replay store throws or times out the
    /// claim is refused (fail closed) with
    /// <see cref="TenantClaimFailureKind.ReplayStoreUnavailable"/>.
    /// </summary>
    ValueTask<TenantClaimVerification> VerifyAsync(
        TenantClaim claim, string serviceToken, CancellationToken cancellationToken = default);
}
