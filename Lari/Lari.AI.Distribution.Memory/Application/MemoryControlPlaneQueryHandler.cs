using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Memory.Application;

/// <summary>
/// Control-plane side <see cref="IControlPlaneQueryHandler"/> for the
/// <c>"memory"</c> capability: thin, read-only wrapper over the <b>existing</b>
/// <see cref="IMemoryPolicyStore"/> the control plane already owns — no new
/// store-access code The
/// tenant/target reverse cross-check already happened one layer below, in
/// <c>GrpcControlPlaneQueryServer</c>.
/// </summary>
public sealed class MemoryControlPlaneQueryHandler(IMemoryPolicyStore policyStore) : IControlPlaneQueryHandler
{
    /// <summary>Query name that returns the memory policy. Takes an optional <c>agentId</c> parameter (a GUID); without a valid one the policy is resolved without an agent.</summary>
    public const string ResolveMemoryPolicy = "resolve-memory-policy";

    /// <inheritdoc/>
    /// <remarks>Always <c>memory</c>.</remarks>
    public string Capability => "memory";

    /// <inheritdoc/>
    /// <remarks>Answers <see cref="ResolveMemoryPolicy"/> with the policy as JSON. An unknown query name comes back as an <c>InvalidRequest</c> failure response, not an exception.</remarks>
    public async Task<ControlPlaneQueryResponse> HandleAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken = default)
        => request.QueryName switch
        {
            ResolveMemoryPolicy => await ResolveMemoryPolicyAsync(request, cancellationToken),
            _ => ControlPlaneQueryResponse.Failure(
                DistributionErrorCode.InvalidRequest, $"Unknown memory query '{request.QueryName}'."),
        };

    private async Task<ControlPlaneQueryResponse> ResolveMemoryPolicyAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken)
    {
        AgentId? agentId = null;
        if (request.Parameters.TryGetValue("agentId", out var agentIdRaw) && Guid.TryParse(agentIdRaw, out var agentGuid))
        {
            agentId = new AgentId(agentGuid);
        }

        var policy = await policyStore.GetAsync(request.TenantId, agentId, cancellationToken);
        return ControlPlaneQueryResponse.Ok(JsonSerializer.SerializeToUtf8Bytes(policy));
    }
}
