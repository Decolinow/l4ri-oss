using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.AspNetCore.Mvc;

namespace Lari.Samples.ControlPlaneHost.Controllers;

/// <summary>
/// Read-only runtime overview for the distributed demo: what the control plane
/// seeded at bootstrap and what each tenant can currently reach
/// (the distribution contract §1). Exists to make
/// host bootstrap observable from a browser/curl — the seeded records are
/// never editable through this surface.
/// </summary>
[ApiController]
[Route("api/admin/runtime")]
public sealed class RuntimeOverviewController(
    ITenantStore tenantStore,
    IModuleEnablementStore enablementStore,
    IRagCatalogStore ragCatalog,
    IRagPolicyStore ragPolicyStore,
    IMemoryPolicyStore memoryPolicyStore) : ControllerBase
{
    private readonly ITenantStore _tenantStore = tenantStore;
    private readonly IModuleEnablementStore _enablementStore = enablementStore;
    private readonly IRagCatalogStore _ragCatalog = ragCatalog;
    private readonly IRagPolicyStore _ragPolicyStore = ragPolicyStore;
    private readonly IMemoryPolicyStore _memoryPolicyStore = memoryPolicyStore;

    /// <summary>Tenant-by-tenant overview of modules, RAG and memory state.</summary>
    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview(CancellationToken cancellationToken)
    {
        var tenants = await _tenantStore.ListAsync(includeDeleted: false, cancellationToken);
        var tenantsOverview = new List<TenantOverviewResponse>(tenants.Count);
        foreach (var tenant in tenants)
        {
            tenantsOverview.Add(await BuildTenantOverviewAsync(tenant.Id, cancellationToken));
        }

        return Ok(tenantsOverview);
    }

    /// <summary>Overview for a single tenant.</summary>
    [HttpGet("overview/{tenantId}")]
    public async Task<IActionResult> GetTenantOverview(string tenantId, CancellationToken cancellationToken)
    {
        var tenant = await _tenantStore.GetAsync(tenantId, cancellationToken);
        if (tenant is null)
        {
            return NotFound(new { message = $"No tenant '{tenantId}' is registered." });
        }

        return Ok(await BuildTenantOverviewAsync(tenantId, cancellationToken));
    }

    private async Task<TenantOverviewResponse> BuildTenantOverviewAsync(string tenantId, CancellationToken cancellationToken)
    {
        var enablements = await _enablementStore.ListAsync(tenantId, cancellationToken);
        var collections = await _ragCatalog.ListCollectionsAsync(tenantId, cancellationToken);
        var ragPolicies = await _ragPolicyStore.ListAsync(tenantId, cancellationToken);
        var memoryPolicy = await _memoryPolicyStore.GetAsync(tenantId, cancellationToken);

        return new TenantOverviewResponse(
            tenantId,
            enablements
                .OrderBy(record => record.ModuleName, StringComparer.OrdinalIgnoreCase)
                .Select(record => new ModuleEnablementResponse(record.ModuleName, record.IsEnabled, record.UpdatedAt, record.UpdatedBy))
                .ToArray(),
            collections.Select(collection => new RagCollectionResponse(
                collection.Name,
                collection.VectorStoreName,
                collection.EmbeddingDimensions,
                collection.IsEnabled,
                collection.QueryLogEnabled)).ToArray(),
            ragPolicies.Select(policy => new RagPolicyResponse(
                policy.Id, policy.Name, policy.HybridSearch.FusionType.ToString(), policy.QueryLogEnabled, policy.UpdatedAt)).ToArray(),
            memoryPolicy.IsEnabled,
            memoryPolicy.RetentionPeriod,
            memoryPolicy.UpdatedAt,
            memoryPolicy.UpdatedBy);
    }
}

public sealed record TenantOverviewResponse(
    string TenantId,
    IReadOnlyList<ModuleEnablementResponse> Modules,
    IReadOnlyList<RagCollectionResponse> RagCollections,
    IReadOnlyList<RagPolicyResponse> RagPolicies,
    bool MemoryEnabled,
    TimeSpan? MemoryRetentionPeriod,
    DateTimeOffset MemoryUpdatedAt,
    string MemoryUpdatedBy);

public sealed record ModuleEnablementResponse(
    string ModuleName,
    bool IsEnabled,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

public sealed record RagCollectionResponse(
    string Name,
    string VectorStoreName,
    int EmbeddingDimensions,
    bool IsEnabled,
    bool QueryLogEnabled);

public sealed record RagPolicyResponse(
    Guid Id,
    string Name,
    string FusionType,
    bool QueryLogEnabled,
    DateTimeOffset UpdatedAt);
