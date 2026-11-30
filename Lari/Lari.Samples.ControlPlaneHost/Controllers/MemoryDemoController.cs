using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Application;
using Microsoft.AspNetCore.Mvc;

namespace Lari.Samples.ControlPlaneHost.Controllers;

/// <summary>
/// Demonstrates the Phase 3 pilot end to end: a control-plane process
/// dispatching a memory result-rank call to whichever module-plane worker the
/// calling tenant is bound to, over the real Distribution gRPC transport
/// (the distribution contract §3.1). Constructs a tenant-bound
/// <see cref="RemoteMemoryResultRanker"/> per request rather than going
/// through DI, to keep this demo controller's wiring obvious to read; a
/// fuller host would resolve the tenant-bound ranker the same way it
/// resolves any other tenant-scoped service.
/// </summary>
[ApiController]
[Route("api/demo/memory")]
public sealed class MemoryDemoController(
    IDistributionTenantBindingStore tenantBindingStore,
    IDistributionTargetCatalog targetCatalog,
    ITenantClaimSigner claimSigner,
    IModuleInvocationClient invocationClient) : ControllerBase
{
    [HttpPost("{tenantId}/rank")]
    public IActionResult Rank(string tenantId, [FromBody] RankRequest request)
    {
        var ranker = CreateRanker(tenantId);
        var ranked = ranker.Rank(request.ResultsByBackend, request.Policy);
        return Ok(ranked);
    }

    private IMemoryResultRanker CreateRanker(string tenantId)
        => new RemoteMemoryResultRanker(tenantId, tenantBindingStore, targetCatalog, claimSigner, invocationClient);
}

public sealed record RankRequest(
    IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> ResultsByBackend,
    MemoryRankingPolicy Policy);
