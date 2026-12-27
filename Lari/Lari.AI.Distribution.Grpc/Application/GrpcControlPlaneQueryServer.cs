using Grpc.Core;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Grpc.Diagnostics;
using Lari.AI.Distribution.Grpc.Protos;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Grpc.Application;

/// <summary>
/// Control-plane side gRPC service: receives <c>Query</c> from a
/// module-plane worker. Checks before any handler runs:
/// 1. Layer 2 — verify the claim against the <em>calling target's</em>
///    ServiceToken (resolved via <see cref="IDistributionTargetCatalog"/>
///    from the request's own declared <c>TargetName</c>), and that the
///    claim's own tenant/capability/operation fields match the outer
///    request — a valid signature alone doesn't bind itself to this call.
/// 2. Reverse tenant/target cross-check — the claimed tenant must actually
///    be bound to that target for this capability
///    (<see cref="IDistributionTenantBindingStore.ListByTargetAsync"/>), so
///    a valid channel credential alone never lets a target ask about a
///    tenant it doesn't serve.
/// Every call — dispatched or rejected — is recorded through the optional
/// <see cref="ISecurityAuditStore"/>, so a rejected claim or a
/// cross-tenant attempt is a security event, not just a debug log line, and
/// traced with a server-side span tagged with the request's <c>TargetName</c> that links to the worker's outbound span.
/// </summary>
public sealed class GrpcControlPlaneQueryServer(
    IControlPlaneQueryHandlerRegistry registry,
    ITenantClaimSigner claimSigner,
    IDistributionTargetCatalog targetCatalog,
    IDistributionTenantBindingStore tenantBindingStore,
    IEnumerable<ISecurityAuditStore>? auditStores = null)
    : ControlPlaneQuery.ControlPlaneQueryBase
{
    private readonly IControlPlaneQueryHandlerRegistry _registry = registry;
    private readonly ITenantClaimSigner _claimSigner = claimSigner;
    private readonly IDistributionTargetCatalog _targetCatalog = targetCatalog;
    private readonly IDistributionTenantBindingStore _tenantBindingStore = tenantBindingStore;
    private readonly ISecurityAuditStore? _securityAudit = auditStores?.FirstOrDefault();

    /// <summary>Handles one control-plane query: resolves the calling target, verifies its claim, checks that the tenant is bound to the target, then runs the handler registered for the capability.</summary>
    /// <param name="request">The wire request.</param>
    /// <param name="context">The server call context.</param>
    /// <returns>The handler's response mapped to the wire type.</returns>
    /// <exception cref="RpcException"><c>PermissionDenied</c> for an unregistered target or an unbound tenant, <c>NotFound</c> when no handler exists for the capability, and the status of a failed claim check.</exception>
    public override async Task<DistQueryResponse> Query(DistQueryRequest request, ServerCallContext context)
    {
        var mapped = request.ToContract();

        using var activity = DistributionDiagnostics.StartServerControlPlaneQuery(
            mapped.TargetName, mapped.Capability, mapped.QueryName);

        try
        {
            if (!_targetCatalog.TryGet(mapped.Capability, mapped.TargetName, out var target))
            {
                throw new RpcException(new Status(
                    StatusCode.PermissionDenied,
                    $"Target '{mapped.TargetName}' is not registered for capability '{mapped.Capability}'."));
            }

            await VerifyClaimOrThrowAsync(mapped, target.ServiceToken, context.CancellationToken).ConfigureAwait(false);

            var boundTenants = await _tenantBindingStore.ListByTargetAsync(
                mapped.TargetName, mapped.Capability, context.CancellationToken);
            if (!boundTenants.Any(b => b.TenantId.Equals(mapped.TenantId, StringComparison.OrdinalIgnoreCase))
                && !await RoutesByDefaultAsync(mapped, context.CancellationToken))
            {
                throw new RpcException(new Status(
                    StatusCode.PermissionDenied,
                    $"Tenant '{mapped.TenantId}' is not bound to target '{mapped.TargetName}' for capability '{mapped.Capability}'."));
            }

            if (!_registry.TryGet(mapped.Capability, out var handler))
            {
                throw new RpcException(new Status(
                    StatusCode.NotFound, $"No control-plane query handler registered for capability '{mapped.Capability}'."));
            }

            var response = await handler.HandleAsync(mapped, context.CancellationToken);
            await RecordAuditAsync(mapped, "Succeeded", error: null, context.CancellationToken).ConfigureAwait(false);
            return response.ToProto();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordAuditAsync(mapped, "Failed", ex.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    // Calls of a tenant with no usable binding go to the capability's default target, so that target may query for it.
    private async ValueTask<bool> RoutesByDefaultAsync(ControlPlaneQueryRequest request, CancellationToken cancellationToken)
    {
        if (_targetCatalog.GetDefault(request.Capability) is not { } fallback
            || !fallback.Name.Equals(request.TargetName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var binding = await _tenantBindingStore.GetAsync(request.TenantId, request.Capability, cancellationToken);
        return binding is null || !_targetCatalog.TryGet(request.Capability, binding.TargetName, out _);
    }

    private async ValueTask VerifyClaimOrThrowAsync(
        ControlPlaneQueryRequest request, string serviceToken, CancellationToken cancellationToken)
    {
        var verification = await _claimSigner.VerifyAsync(request.Claim, serviceToken, cancellationToken).ConfigureAwait(false);
        if (!verification.IsValid)
        {
            // A replay-store outage is Unavailable (fail closed, retryable), a bad claim is Unauthenticated.
            var code = verification.Kind == TenantClaimFailureKind.ReplayStoreUnavailable
                ? StatusCode.Unavailable
                : StatusCode.Unauthenticated;
            throw new RpcException(new Status(code, verification.FailureReason ?? "Invalid tenant claim."));
        }

        if (!request.Claim.TenantId.Equals(request.TenantId, StringComparison.Ordinal)
            || !request.Claim.Capability.Equals(request.Capability, StringComparison.Ordinal)
            || !request.Claim.Operation.Equals(request.QueryName, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated, "The tenant claim does not match the request's tenant/capability/query."));
        }

        if (!request.Claim.TargetName.Equals(request.TargetName, StringComparison.OrdinalIgnoreCase))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated, "The tenant claim is not bound to the target named in the request."));
        }
    }

    private async ValueTask RecordAuditAsync(
        ControlPlaneQueryRequest request,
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
                $"dist:{request.TargetName}",
                outcome == "Succeeded"
                    ? SecurityAuditAction.ControlPlaneQuerySucceeded
                    : SecurityAuditAction.ControlPlaneQueryFailed,
                $"TargetName={request.TargetName};TenantId={request.TenantId};Capability={request.Capability};" +
                $"QueryName={request.QueryName};Outcome={outcome};Error={error ?? string.Empty}",
                DateTimeOffset.UtcNow);

            await _securityAudit.RecordAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The audit path must never break the data plane.
        }
    }
}
