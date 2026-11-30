using Grpc.Core;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Diagnostics;
using Lari.AI.Distribution.Grpc.Protos;
using Lari.AI.Distribution.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Distribution.Grpc.Application;

/// <summary>
/// Module-plane side gRPC service: receives <c>Invoke</c>/<c>InvokeStream</c>
/// from the control plane, verifies the inbound <see cref="TenantClaim"/>
/// against this worker's own <see cref="ModuleWorkerOptions.ServiceToken"/>
/// before touching any handler, then
/// dispatches through <see cref="IModuleInvocationHandlerRegistry"/>.
/// Each call is traced with a server-side span tagged with this worker's own
/// <see cref="ModuleWorkerOptions.TargetName"/> that links to the
/// control plane's outbound span through the ambient trace context.
/// </summary>
public sealed class GrpcModuleInvocationServer(
    IModuleInvocationHandlerRegistry registry,
    ITenantClaimSigner claimSigner,
    IOptions<ModuleWorkerOptions> workerOptions,
    IEnumerable<ISecurityAuditStore>? auditStores = null)
    : ModuleInvocation.ModuleInvocationBase
{
    private readonly ISecurityAuditStore? _securityAudit = auditStores?.FirstOrDefault();
    private readonly IModuleInvocationHandlerRegistry _registry = registry;
    private readonly ITenantClaimSigner _claimSigner = claimSigner;
    private readonly ModuleWorkerOptions _workerOptions = workerOptions.Value;

    /// <summary>Handles one unary invocation: verifies the claim, then runs the handler registered for the capability.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="context">The server call context.</param>
    /// <returns>The handler's response mapped to the wire type.</returns>
    /// <exception cref="RpcException"><c>Unauthenticated</c> for an invalid claim, <c>Unavailable</c> when the replay store cannot record the nonce, <c>NotFound</c> when no handler exists for the capability.</exception>
    public override async Task<DistInvokeResponse> Invoke(DistInvokeRequest request, ServerCallContext context)
    {
        var mapped = request.ToContract();

        using var activity = DistributionDiagnostics.StartServerInvokeModule(
            _workerOptions.TargetName, mapped.Capability, mapped.Operation);

        try
        {
            await VerifyClaimOrThrowAsync(mapped, context.CancellationToken).ConfigureAwait(false);

            if (!_registry.TryGet(mapped.Capability, out var handler))
            {
                throw new RpcException(new Status(
                    StatusCode.NotFound, $"No module invocation handler registered for capability '{mapped.Capability}'."));
            }

            var response = await handler.HandleAsync(mapped, context.CancellationToken);
            return response.ToProto();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetTag("error", true);
            activity?.SetTag("error.message", ex.Message);
            throw;
        }
    }

    /// <summary>Handles one streaming invocation: verifies the claim, then writes each chunk of the registered handler to the response stream.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="responseStream">Receives the chunks.</param>
    /// <param name="context">The server call context.</param>
    /// <returns>A task that completes when the handler's stream ends.</returns>
    /// <exception cref="RpcException">The same statuses as <see cref="Invoke"/>.</exception>
    public override async Task InvokeStream(
        DistInvokeRequest request, IServerStreamWriter<DistInvokeChunk> responseStream, ServerCallContext context)
    {
        var mapped = request.ToContract();

        using var activity = DistributionDiagnostics.StartServerInvokeModuleStream(
            _workerOptions.TargetName, mapped.Capability, mapped.Operation);

        try
        {
            await VerifyClaimOrThrowAsync(mapped, context.CancellationToken).ConfigureAwait(false);

            if (!_registry.TryGet(mapped.Capability, out var handler))
            {
                throw new RpcException(new Status(
                    StatusCode.NotFound, $"No module invocation handler registered for capability '{mapped.Capability}'."));
            }

            await foreach (var chunk in handler.HandleStreamAsync(mapped, context.CancellationToken))
            {
                await responseStream.WriteAsync(chunk.ToProto(), context.CancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetTag("error", true);
            activity?.SetTag("error.message", ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Verifies the claim's signature/expiry/nonce, then — just as
    /// important — that the claim's own <c>TenantId</c>/<c>Capability</c>/
    /// <c>Operation</c> actually match the outer request's fields. Without
    /// this second check, a validly-signed claim minted for one
    /// (tenant, capability, operation) could be replayed unchanged
    /// alongside a request whose outer fields say something else entirely
    /// — the signature alone doesn't bind itself to *this* call. The claim must
    /// also name this worker's own target and capability: a claim minted for
    /// another target is refused even when both share a service token.
    /// </summary>
    private async ValueTask VerifyClaimOrThrowAsync(ModuleInvocationRequest request, CancellationToken cancellationToken)
    {
        var verification = await _claimSigner
            .VerifyAsync(request.Claim, _workerOptions.ServiceToken, cancellationToken).ConfigureAwait(false);
        if (!verification.IsValid)
        {
            if (verification.Kind == TenantClaimFailureKind.ReplayStoreUnavailable)
            {
                // Fail closed: one-time use could not be recorded, so the call is refused and audited.
                await RecordReplayStoreFailureAsync(request, verification.FailureReason).ConfigureAwait(false);
                throw new RpcException(new Status(
                    StatusCode.Unavailable, verification.FailureReason ?? "The claim replay store is unavailable."));
            }

            throw new RpcException(new Status(
                StatusCode.Unauthenticated, verification.FailureReason ?? "Invalid tenant claim."));
        }

        if (!request.Claim.TenantId.Equals(request.TenantId, StringComparison.Ordinal)
            || !request.Claim.Capability.Equals(request.Capability, StringComparison.Ordinal)
            || !request.Claim.Operation.Equals(request.Operation, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated, "The tenant claim does not match the request's tenant/capability/operation."));
        }

        if (!request.Claim.TargetName.Equals(_workerOptions.TargetName, StringComparison.OrdinalIgnoreCase)
            || !request.Claim.Capability.Equals(_workerOptions.Capability, StringComparison.OrdinalIgnoreCase))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated, "The tenant claim is not bound to this worker's target and capability."));
        }
    }

    private async ValueTask RecordReplayStoreFailureAsync(ModuleInvocationRequest request, string? error)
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
                $"dist:{_workerOptions.TargetName}",
                SecurityAuditAction.ModuleInvocationFailed,
                $"TargetName={_workerOptions.TargetName};TenantId={request.TenantId};Capability={request.Capability};" +
                $"Operation={request.Operation};Outcome=ClaimReplayStoreUnavailable;Error={error ?? string.Empty}",
                DateTimeOffset.UtcNow);

            await _securityAudit.RecordAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The audit path must never break the data plane.
        }
    }
}
