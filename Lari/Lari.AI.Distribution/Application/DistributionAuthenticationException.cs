using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Application;

/// <summary>
/// An invalid/expired/wrong-signature/replayed <see cref="TenantClaim"/>
/// was rejected at the transport boundary, before reaching any
/// capability handler.
/// </summary>
public sealed class DistributionAuthenticationException(string reason)
    : DistributionException(DistributionErrorCode.AuthenticationFailed, reason);
