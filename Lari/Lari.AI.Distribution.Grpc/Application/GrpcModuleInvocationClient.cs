using System.Collections.Concurrent;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Diagnostics;
using Lari.AI.Distribution.Grpc.Protos;
using Lari.AI.Distribution.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Distribution.Grpc.Application;

/// <summary>
/// Control-plane side <see cref="IModuleInvocationClient"/>: dials whichever
/// module-plane worker the caller resolved, caching one <see cref="GrpcChannel"/> per target endpoint.
/// For <see cref="DistributionAuthMode.Mtls"/> targets the
/// channel is built to present the client certificate resolved through
/// the client certificate provider, and every call carries the
/// certificate in the standard <c>X-Forwarded-Client-Cert</c> header so
/// mesh-terminated deployments and the loopback harness see the same
/// identity. Every outbound call is recorded through the optional
/// <see cref="ISecurityAuditStore"/>, success and failure alike.
/// The unary path applies a <em>bounded</em> retry with exponential backoff
/// on transient transport failures for requests marked
/// <see cref="ModuleInvocationRequest.IsIdempotent"/> only — a write is sent
/// once, because a transient status can be reported after the worker already
/// committed it. The bound
/// (<see cref="DistributionTransportOptions.MaxRetryAttempts"/>) is the
/// circuit-breaker, so a downed worker is never retried forever, and retries
/// keep the original per-call deadline so the whole logical call still fits
/// inside <see cref="DistributionTarget.CallTimeout"/>. Each retried attempt
/// re-signs the <see cref="TenantClaim"/> with a fresh nonce (using the
/// target's <see cref="DistributionTarget.ServiceToken"/>), preserving the
/// tenant/capability/operation — otherwise the worker's replay protection would reject the retried request as a
/// replay of the same nonce. The streaming path is <em>never</em> retried: a
/// stream that already emitted chunks cannot be safely resumed from the
/// caller's consumption point.
/// </summary>
public sealed class GrpcModuleInvocationClient : IModuleInvocationClient, IDisposable
{
    private const string ForwardedClientCertHeader = "x-forwarded-client-cert";
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, GrpcChannel> _channels = new();
    private readonly Func<Uri, GrpcChannel>? _channelFactory;
    private readonly Func<DistributionTarget, X509Certificate2?>? _clientCertificateProvider;
    private readonly ISecurityAuditStore? _securityAudit;
    private readonly DistributionTransportOptions _retryOptions;
    private readonly ITenantClaimSigner _claimSigner;

    /// <summary>Creates the client. Channels are created on demand and cached for the lifetime of the client.</summary>
    /// <param name="channelFactory">Builds the channel for an endpoint; replaces the default channel, including the client certificate handling, when set.</param>
    /// <param name="clientCertificateProvider">Supplies the client certificate of a target that uses <see cref="DistributionAuthMode.Mtls"/>; none when <see langword="null"/>.</param>
    /// <param name="auditStores">When given, the first store records every call; no audit when <see langword="null"/> or empty.</param>
    /// <param name="options">Retry bound and base delay; the defaults when <see langword="null"/>.</param>
    /// <param name="claimSigner">Signs the claim of a retried attempt; a default <see cref="TenantClaimSigner"/> when <see langword="null"/>.</param>
    public GrpcModuleInvocationClient(
        Func<Uri, GrpcChannel>? channelFactory = null,
        Func<DistributionTarget, X509Certificate2?>? clientCertificateProvider = null,
        IEnumerable<ISecurityAuditStore>? auditStores = null,
        IOptions<DistributionTransportOptions>? options = null,
        ITenantClaimSigner? claimSigner = null)
    {
        _channelFactory = channelFactory;
        _clientCertificateProvider = clientCertificateProvider;
        _securityAudit = auditStores?.FirstOrDefault();
        _retryOptions = options?.Value ?? new DistributionTransportOptions();
        _claimSigner = claimSigner ?? new TenantClaimSigner();
    }

    /// <inheritdoc/>
    /// <remarks>The deadline is <see cref="DistributionTarget.CallTimeout"/> from the start of the call. Only idempotent requests are retried, and only after <c>Unavailable</c> or <c>DeadlineExceeded</c>, with exponential backoff capped at 10 seconds; no retry is made when the delay would pass the deadline. The outcome is audited (a failure to audit is swallowed). Throws <see cref="ArgumentNullException"/> for a <see langword="null"/> argument, <see cref="InvalidOperationException"/> when an mTLS target has no client certificate, and the <see cref="RpcException"/> of a failed call.</remarks>
    public async Task<ModuleInvocationResponse> InvokeAsync(
        DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(request);

        using var activity = DistributionDiagnostics.StartInvokeModule(
            target.Name, request.Capability, request.Operation);

        try
        {
            var clientCertificate = ResolveClientCertificate(target);
            var channel = ResolveChannel(target, clientCertificate);
            var headers = CreateChannelMetadata(clientCertificate);
            var client = new ModuleInvocation.ModuleInvocationClient(channel);
            var deadline = DateTime.UtcNow.Add(target.CallTimeout);

            // Only idempotent requests are retried: a non-idempotent (write) request
            // may already have been received and committed by the worker when a
            // transient status reaches us, so re-sending it would duplicate its effect.
            var attemptsRemaining = request.IsIdempotent ? _retryOptions.MaxRetryAttempts : 0;
            while (true)
            {
                try
                {
                    var response = await client.InvokeAsync(request.ToProto(), headers, deadline, cancellationToken);
                    await RecordAuditAsync(target, request, "Succeeded", error: null, cancellationToken).ConfigureAwait(false);
                    return response.ToContract();
                }
                catch (RpcException ex) when (IsTransient(ex.StatusCode) && attemptsRemaining > 0)
                {
                    attemptsRemaining--;
                    var retryAttempt = _retryOptions.MaxRetryAttempts - attemptsRemaining;
                    activity?.SetTag("lari.distribution.retry_count", retryAttempt);
                    var delay = ComputeRetryDelay(retryAttempt);
                    if (DateTime.UtcNow.Add(delay) >= deadline)
                    {
                        // No time left for another attempt inside the call's
                        // deadline — surface the transient failure.
                        throw;
                    }

                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

                    // Re-sign with a fresh nonce so the worker's replay
                    // protection accepts the retried attempt.
                    request = ResignRequest(target, request);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetTag("error", true);
            activity?.SetTag("error.message", ex.Message);
            await RecordAuditAsync(target, request, "Failed", ex.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Never retried. The outcome is audited when the enumeration ends, as failed when it ended before the stream completed (for example, when the consumer stopped early).</remarks>
    public async IAsyncEnumerable<ModuleInvocationChunk> InvokeStreamAsync(
        DistributionTarget target,
        ModuleInvocationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(request);

        using var activity = DistributionDiagnostics.StartInvokeModuleStream(
            target.Name, request.Capability, request.Operation);

        var clientCertificate = ResolveClientCertificate(target);
        var channel = ResolveChannel(target, clientCertificate);
        var headers = CreateChannelMetadata(clientCertificate);
        var client = new ModuleInvocation.ModuleInvocationClient(channel);

        var succeeded = false;
        try
        {
            using var call = client.InvokeStream(
                request.ToProto(), headers, DateTime.UtcNow.Add(target.CallTimeout), cancellationToken);

            await foreach (var chunk in call.ResponseStream.ReadAllAsync(cancellationToken))
            {
                yield return chunk.ToContract();
            }

            succeeded = true;
        }
        finally
        {
            // C# forbids `yield return` inside a try block that has a catch,
            // so the terminal outcome (success vs. failure) is recorded here,
            // the same way the audit entry is.
            if (!succeeded)
            {
                activity?.SetTag("error", true);
                activity?.SetTag("error.message", "The module invocation stream ended before completion.");
            }

            await RecordAuditAsync(
                target,
                request,
                succeeded ? "Succeeded" : "Failed",
                succeeded ? null : "The module invocation stream ended before completion.",
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Transient status codes worth retrying. Deliberately narrow
    /// and conservative: <c>Unavailable</c> (the worker is unreachable/crashed
    /// — the canonical transient signal) and <c>DeadlineExceeded</c>. A
    /// rejected claim (<c>Unauthenticated</c>), a missing handler
    /// (<c>NotFound</c>), or an application error (<c>Internal</c>) is never
    /// retried — retrying those would amplify a non-transient failure and
    /// hide a bug or a misconfiguration.
    /// </summary>
    private static bool IsTransient(StatusCode statusCode)
        => statusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded;

    /// <summary>
    /// Exponential backoff for the <paramref name="attempt"/>-th retry
    /// (1-based): <c>RetryBaseDelay * 2^(attempt-1)</c>, capped so a
    /// misconfigured base delay can't overflow or produce unbounded sleeps.
    /// No jitter: keeps the retry behavior deterministic and testable.
    /// </summary>
    private TimeSpan ComputeRetryDelay(int attempt)
    {
        var multiplier = Math.Pow(2, attempt - 1);
        var millis = _retryOptions.RetryBaseDelay.TotalMilliseconds * multiplier;
        return TimeSpan.FromMilliseconds(Math.Min(millis, MaxRetryDelay.TotalMilliseconds));
    }

    /// <summary>
    /// Mints a fresh <see cref="TenantClaim"/> for a retried attempt: same
    /// tenant/capability/operation, new nonce + expiry, signed with the
    /// target's ServiceToken. The caller's original claim is intentionally
    /// left untouched on the first attempt — only retries re-sign, because
    /// the worker's replay protection tracks seen nonces and would reject an
    /// otherwise-valid retried request as a replay.
    /// </summary>
    private ModuleInvocationRequest ResignRequest(DistributionTarget target, ModuleInvocationRequest request)
        => request with
        {
            Claim = _claimSigner.Sign(
                request.TenantId, request.Capability, request.Operation, target.Name, target.ServiceToken),
        };

    private X509Certificate2? ResolveClientCertificate(DistributionTarget target)
    {
        if (target.AuthMode != DistributionAuthMode.Mtls)
        {
            return null;
        }

        var certificate = _clientCertificateProvider?.Invoke(target);
        if (certificate is null)
        {
            throw new InvalidOperationException(
                $"Target '{target.Name}' uses AuthMode=Mtls but no client certificate is configured for it. " +
                "Register a client certificate provider on GrpcModuleInvocationClient or switch the target to AuthMode=ServiceToken.");
        }

        return certificate;
    }

    private GrpcChannel ResolveChannel(DistributionTarget target, X509Certificate2? clientCertificate)
    {
        var cacheKey = clientCertificate is null
            ? target.Endpoint.ToString()
            : $"{target.Endpoint}|{clientCertificate.Thumbprint}";

        return _channels.GetOrAdd(cacheKey, _ => BuildChannel(target, clientCertificate));
    }

    private GrpcChannel BuildChannel(DistributionTarget target, X509Certificate2? clientCertificate)
    {
        if (_channelFactory is not null)
        {
            return _channelFactory(target.Endpoint);
        }

        var (address, options) = GrpcChannelTarget.Resolve(target.Endpoint, _retryOptions);
        if (clientCertificate is null)
        {
            return GrpcChannel.ForAddress(address, options);
        }

        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { clientCertificate },
            },
        };

        options.HttpHandler = handler;
        return GrpcChannel.ForAddress(address, options);
    }

    /// <summary>
    /// The size limits of an outbound channel are the ones the transport is configured with (<see cref="DistributionTransportOptions.MaxReceiveMessageSize"/>
    /// for the answers it reads, <see cref="DistributionTransportOptions.MaxSendMessageSize"/> for the requests it sends), so a result the
    /// worker is allowed to send is not refused by the client's own default of 4 MiB.
    /// </summary>
    internal static GrpcChannelOptions CreateChannelOptions(DistributionTransportOptions options)
        => new()
        {
            MaxReceiveMessageSize = options.MaxReceiveMessageSize,
            MaxSendMessageSize = options.MaxSendMessageSize,
        };

    private static Metadata? CreateChannelMetadata(X509Certificate2? clientCertificate)
        => clientCertificate is null
            ? null
            : new Metadata { { ForwardedClientCertHeader, Convert.ToBase64String(clientCertificate.RawData) } };

    private async ValueTask RecordAuditAsync(
        DistributionTarget target,
        ModuleInvocationRequest request,
        string outcome,
        string? error,
        CancellationToken cancellationToken)
    {
        if (_securityAudit is null)
        {
            return;
        }

        try
        {
            var entry = new SecurityAuditEntry(
                Guid.CreateVersion7(),
                request.TenantId,
                UserId: null,
                $"dist:{target.Name}",
                outcome == "Succeeded"
                    ? SecurityAuditAction.ModuleInvocationSucceeded
                    : SecurityAuditAction.ModuleInvocationFailed,
                $"TargetName={target.Name};TenantId={request.TenantId};Capability={request.Capability};" +
                $"Operation={request.Operation};Outcome={outcome};Error={error ?? string.Empty}",
                DateTimeOffset.UtcNow);

            await _securityAudit.RecordAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The audit path must never break the data plane.
        }
    }

    /// <summary>Disposes every cached channel and empties the cache.</summary>
    public void Dispose()
    {
        foreach (var channel in _channels.Values)
        {
            channel.Dispose();
        }

        _channels.Clear();
    }
}
