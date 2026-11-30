using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Application;

/// <summary>
/// HMAC-SHA256 <see cref="ITenantClaimSigner"/> — signs/verifies a
/// <see cref="TenantClaim"/> using a resolved target's ServiceToken as the
/// key. Registers each verified claim's
/// nonce, scoped by target name, in an <see cref="IClaimReplayStore"/> for the
/// claim's lifetime plus a clock-skew allowance, so an otherwise-valid,
/// unexpired claim cannot be replayed (a valid signature alone is not enough).
/// The default store is in memory (one process); a shared store makes the
/// protection hold across replicas and restarts and fails closed on outage.
/// </summary>
public sealed class TenantClaimSigner : ITenantClaimSigner
{
    private static readonly TimeSpan DefaultClaimLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultClockSkew = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultReplayStoreTimeout = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _claimLifetime;
    private readonly TimeProvider _timeProvider;
    private readonly IClaimReplayStore _replayStore;
    private readonly TimeSpan _clockSkew;
    private readonly TimeSpan _replayStoreTimeout;

    /// <summary>Creates the signer; every parameter is optional and falls back to the default.</summary>
    /// <param name="claimLifetime">How long a signed claim is valid; 30 seconds by default.</param>
    /// <param name="timeProvider">Time source for expiry checks; <see cref="TimeProvider.System"/> by default.</param>
    /// <param name="replayStore">Where the nonce of each verified claim is registered; a process-local <see cref="InMemoryClaimReplayStore"/> by default.</param>
    /// <param name="clockSkew">Extra time a nonce is remembered beyond the claim's expiry; 5 seconds by default.</param>
    /// <param name="replayStoreTimeout">Longest wait for the replay store to answer before the claim is refused; 2 seconds by default.</param>
    public TenantClaimSigner(
        TimeSpan? claimLifetime = null,
        TimeProvider? timeProvider = null,
        IClaimReplayStore? replayStore = null,
        TimeSpan? clockSkew = null,
        TimeSpan? replayStoreTimeout = null)
    {
        _claimLifetime = claimLifetime ?? DefaultClaimLifetime;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _replayStore = replayStore ?? new InMemoryClaimReplayStore(_timeProvider);
        _clockSkew = clockSkew ?? DefaultClockSkew;
        _replayStoreTimeout = replayStoreTimeout ?? DefaultReplayStoreTimeout;
    }

    /// <inheritdoc/>
    /// <remarks>The signature is the upper-case hex HMAC-SHA256, keyed with <paramref name="serviceToken"/> (UTF-8), of the claim's <c>SigningPayload()</c>; the claim expires after the configured lifetime and carries a fresh random nonce. Throws <see cref="ArgumentException"/> when any argument is null or white space.</remarks>
    public TenantClaim Sign(string tenantId, string capability, string operation, string targetName, string serviceToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceToken);

        var expiresAt = _timeProvider.GetUtcNow().Add(_claimLifetime);
        var nonce = Guid.NewGuid().ToString("N");

        var unsigned = new TenantClaim(tenantId, capability, operation, targetName, expiresAt, nonce, Signature: string.Empty);
        var signature = ComputeSignature(unsigned.SigningPayload(), serviceToken);

        return unsigned with { Signature = signature };
    }

    /// <inheritdoc/>
    /// <remarks>Checks, in order: the claim names a target, it has not expired, the signature matches (constant-time comparison; a non-hex signature simply fails), then registers target name plus nonce in the replay store with the claim expiry plus the clock skew. A store failure or timeout fails closed (<see cref="TenantClaimFailureKind.ReplayStoreUnavailable"/>); cancellation requested by the caller is rethrown.</remarks>
    public async ValueTask<TenantClaimVerification> VerifyAsync(
        TenantClaim claim, string serviceToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceToken);

        var now = _timeProvider.GetUtcNow();

        if (string.IsNullOrWhiteSpace(claim.TargetName))
        {
            return TenantClaimVerification.Rejected(
                "The tenant claim does not name a target; the peer that signed it must be upgraded.");
        }

        if (claim.ExpiresAt <= now)
        {
            return TenantClaimVerification.Rejected("The tenant claim has expired.");
        }

        var expectedSignature = ComputeSignature(claim.SigningPayload(), serviceToken);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedSignature),
                TryDecodeHex(claim.Signature)))
        {
            return TenantClaimVerification.Rejected("The tenant claim signature is invalid.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_replayStoreTimeout);

        bool firstUse;
        try
        {
            firstUse = await _replayStore
                .TryRegisterAsync(claim.TargetName, claim.Nonce, claim.ExpiresAt + _clockSkew, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail closed: if one-time use cannot be recorded, the claim is not admitted.
            return TenantClaimVerification.StoreUnavailable(
                $"The claim replay store is unavailable ({ex.GetType().Name}); the tenant claim was refused.");
        }

        return firstUse
            ? TenantClaimVerification.Valid
            : TenantClaimVerification.Rejected("The tenant claim nonce has already been used (replay rejected).");
    }

    private static byte[] TryDecodeHex(string value)
    {
        try
        {
            return Convert.FromHexString(value);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static string ComputeSignature(string payload, string serviceToken)
    {
        var keyBytes = Encoding.UTF8.GetBytes(serviceToken);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var hash = HMACSHA256.HashData(keyBytes, payloadBytes);
        return Convert.ToHexString(hash);
    }
}
