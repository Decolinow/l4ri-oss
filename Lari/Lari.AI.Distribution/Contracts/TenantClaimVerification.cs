namespace Lari.AI.Distribution.Contracts;

/// <summary>Why a tenant claim was not accepted.</summary>
public enum TenantClaimFailureKind
{
    /// <summary>The claim is accepted.</summary>
    None,

    /// <summary>Expired, malformed, wrongly signed or replayed: the claim itself is bad.</summary>
    Rejected,

    /// <summary>
    /// The shared replay store threw or timed out, so one-time use could not be
    /// guaranteed and the claim was refused (fail closed). Retryable by the caller.
    /// </summary>
    ReplayStoreUnavailable,
}

/// <summary>Outcome of <c>ITenantClaimSigner.VerifyAsync</c>.</summary>
public sealed record TenantClaimVerification(TenantClaimFailureKind Kind, string? FailureReason)
{
    /// <summary><see langword="true"/> when the claim was accepted (<see cref="Kind"/> is <c>None</c>).</summary>
    public bool IsValid => Kind == TenantClaimFailureKind.None;

    /// <summary>The shared accepted outcome.</summary>
    public static TenantClaimVerification Valid { get; } = new(TenantClaimFailureKind.None, null);

    /// <summary>Creates a rejection for a claim that is itself bad.</summary>
    /// <param name="reason">Why the claim was rejected.</param>
    /// <returns>A verification with kind <c>Rejected</c>.</returns>
    public static TenantClaimVerification Rejected(string reason) => new(TenantClaimFailureKind.Rejected, reason);

    /// <summary>Creates a refusal because the replay store was unavailable; the caller may retry.</summary>
    /// <param name="reason">Why the claim was refused.</param>
    /// <returns>A verification with kind <c>ReplayStoreUnavailable</c>.</returns>
    public static TenantClaimVerification StoreUnavailable(string reason)
        => new(TenantClaimFailureKind.ReplayStoreUnavailable, reason);
}
