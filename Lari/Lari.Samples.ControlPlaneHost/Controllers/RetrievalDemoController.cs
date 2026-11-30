using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Application;
using Microsoft.AspNetCore.Mvc;

namespace Lari.Samples.ControlPlaneHost.Controllers;

/// <summary>
/// Demonstrates the Phase 2 pilot end to end: a control-plane process
/// dispatching a RAG search/ingest to whichever module-plane worker the
/// calling tenant is bound to, over the real Distribution gRPC transport
/// (the distribution contract §3.1). Constructs a tenant-bound
/// <see cref="RemoteRagService"/> per request rather than going through
/// <c>IRagServiceFactory</c>/dependency injection, to keep this demo
/// controller's wiring obvious to read; a fuller host would resolve
/// <c>IRagServiceFactory</c> (bound to <see cref="RemoteRagServiceFactory"/>
/// when the capability's <c>Placement</c> is <c>Remote</c>) the same way it
/// resolves any other tenant-scoped service.
/// </summary>
[ApiController]
[Route("api/demo/retrieval")]
public sealed class RetrievalDemoController(
    IDistributionTenantBindingStore tenantBindingStore,
    IDistributionTargetCatalog targetCatalog,
    ITenantClaimSigner claimSigner,
    IModuleInvocationClient invocationClient) : ControllerBase
{
    [HttpPost("{tenantId}/search")]
    public async Task<IActionResult> Search(string tenantId, [FromBody] SearchRequest request, CancellationToken cancellationToken)
    {
        var service = CreateService(tenantId);
        var results = await service.SearchAsync(request.CollectionName, request.Query, request.Limit, cancellationToken);
        return Ok(results);
    }

    [HttpPost("{tenantId}/ingest")]
    public async Task<IActionResult> Ingest(string tenantId, [FromBody] IngestRequest request, CancellationToken cancellationToken)
    {
        var service = CreateService(tenantId);
        await service.IngestAsync(request.CollectionName, request.Documents, cancellationToken);
        return Ok();
    }

    private IRagService CreateService(string tenantId)
        => new RemoteRagService(tenantId, tenantBindingStore, targetCatalog, claimSigner, invocationClient);
}

public sealed record SearchRequest(string CollectionName, string Query, int Limit = 5);

public sealed record IngestRequest(string CollectionName, IReadOnlyList<RagDocument> Documents);
