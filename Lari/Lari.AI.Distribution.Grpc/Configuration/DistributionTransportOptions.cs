namespace Lari.AI.Distribution.Grpc.Configuration;

/// <summary>
/// Wire-level options for the Distribution gRPC transport itself —
/// independent of any specific target/binding. Bound from the <c>distribution-grpc</c> module's parameters.
/// </summary>
public sealed class DistributionTransportOptions
{
    /// <summary>Default for <see cref="MinServiceTokenLength"/>.</summary>
    public const int DefaultMinServiceTokenLength = 32;

    /// <summary>Whether the control-plane gRPC services are mapped. Default <see langword="true"/>. Bound from <c>Modules:distribution-grpc:Enabled</c>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Shortest <c>ServiceToken</c> the control plane accepts for a target and a
    /// worker accepts for itself at startup. A shorter token is a configuration
    /// error. Bound from <c>Modules:distribution-grpc:MinServiceTokenLength</c>.
    /// </summary>
    public int MinServiceTokenLength { get; set; } = DefaultMinServiceTokenLength;

    /// <summary>
    /// Where tenant-claim nonces are remembered. <see cref="ClaimReplayStoreMode.Memory"/>
    /// (default) is per process; <see cref="ClaimReplayStoreMode.Shared"/> requires a
    /// shared <c>IClaimReplayStore</c> (for example Redis) and fails closed when it is
    /// unavailable. Bound from <c>Modules:distribution-grpc:ClaimReplayStore</c>.
    /// </summary>
    public ClaimReplayStoreMode ClaimReplayStore { get; set; } = ClaimReplayStoreMode.Memory;

    /// <summary>
    /// Allowance added to a claim's expiry before its nonce may be forgotten, so a claim
    /// presented near expiry on a node with a slower clock is still rejected as a replay.
    /// Bound from <c>Modules:distribution-grpc:ClaimClockSkewSeconds</c> (default 5).
    /// </summary>
    public TimeSpan ClaimClockSkew { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How the calls of an outbound channel are spread over the addresses of an endpoint. Bound from
    /// <c>Modules:distribution-grpc:LoadBalancing</c> (<c>none</c> or <c>round-robin</c>). Default <see cref="DistributionLoadBalancing.None"/>.
    /// </summary>
    public DistributionLoadBalancing LoadBalancing { get; set; } = DistributionLoadBalancing.None;

    /// <summary>Largest message the server accepts, in bytes, and the largest answer the outbound client reads. Default 4 MiB (4194304). Bound from <c>Modules:distribution-grpc:MaxReceiveMessageSize</c>.</summary>
    public int MaxReceiveMessageSize { get; set; } = 4 * 1024 * 1024;
    /// <summary>Largest message the server sends, in bytes, and the largest request the outbound client sends. Default 4 MiB (4194304). Bound from <c>Modules:distribution-grpc:MaxSendMessageSize</c>.</summary>
    public int MaxSendMessageSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// When <c>true</c>, inbound <c>InvokeModule</c>/<c>QueryControlPlane</c>
    /// calls must present a client certificate accepted by
    /// <see cref="Security.IMtlsClientCertificateValidator"/> (mTLS channel
    /// auth for <c>AuthMode = Mtls</c> targets). Bound from
    /// <c>Modules:distribution-grpc:RequireClientCertificate</c>.
    /// </summary>
    public bool RequireClientCertificate { get; set; }

    /// <summary>
    /// Thumbprints (hex, case-insensitive) of client certificates accepted
    /// for mTLS channel auth. An empty list fails closed — every call is
    /// rejected. Bound from
    /// <c>Modules:distribution-grpc:AllowedClientCertificateThumbprints</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedClientCertificateThumbprints { get; set; } = [];

    /// <summary>
    /// IP addresses or CIDR ranges (for example <c>10.0.0.5</c> or
    /// <c>10.0.0.0/24</c>) of the proxies or mesh sidecars allowed to forward
    /// a verified client identity in the <c>X-Forwarded-Client-Cert</c>
    /// header. The header is honored only when the direct peer address is in
    /// this list. An empty list (the default) fails closed: the header is
    /// ignored and only a real TLS peer certificate is accepted. Bound from
    /// <c>Modules:distribution-grpc:TrustedProxyAddresses</c> (comma-separated).
    /// </summary>
    public IReadOnlyList<string> TrustedProxyAddresses { get; set; } = [];

    /// <summary>
    /// Bounded retry: maximum number of retry attempts the
    /// control-plane <c>InvokeModule</c> client makes after a <em>transient</em>
    /// transport failure (<c>Unavailable</c>/<c>DeadlineExceeded</c>). A
    /// finite bound is the circuit-breaker: retries never run indefinitely.
    /// Retries keep the original per-call deadline, so the whole logical call
    /// (initial attempt + retries) still fits inside
    /// <see cref="Domain.DistributionTarget.CallTimeout"/>. Bound from
    /// <c>Modules:distribution-grpc:MaxRetryAttempts</c>. The streaming path
    /// is never retried — a partially-consumed stream cannot be resumed.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 2;

    /// <summary>
    /// Bounded retry: base delay between retry attempts, grown
    /// exponentially (<c>base * 2^(attempt-1)</c>) per attempt. Bound from
    /// <c>Modules:distribution-grpc:RetryBaseDelayMs</c>.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);
}
