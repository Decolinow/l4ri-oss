using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Mvc;

namespace Lari.Samples.ControlPlaneHost.Controllers;

/// <summary>
/// Minimal reference implementation of the two admin surfaces described in
/// the distribution contract §7: the host-only
/// target catalog (§7.1, read-only here — never created/edited through
/// this API) and the tenant-editable capability binding (§7.2, the
/// <c>distribution-{capability}:TargetName</c> parameter). This is a
/// sample implementation kept in a dedicated host so the reusable
/// Distribution packages do not depend on any application's controller set.
/// </summary>
[ApiController]
[Route("api/admin/distribution")]
public sealed class DistributionAdminController(
    IDistributionTargetCatalog targetCatalog,
    IDistributionTenantBindingStore tenantBindingStore) : ControllerBase
{
    private readonly IDistributionTargetCatalog _targetCatalog = targetCatalog;
    private readonly IDistributionTenantBindingStore _tenantBindingStore = tenantBindingStore;

    /// <summary>Lists every registered target for a capability — §7.1, masked secret, never editable here.</summary>
    [HttpGet("targets/{capability}")]
    public IActionResult ListTargets(string capability)
    {
        var targets = _targetCatalog.List(capability)
            .Select(ToTargetResponse)
            .OrderBy(target => target.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Ok(targets);
    }

    /// <summary>
    /// Resolves which target a tenant's capability calls currently land on
    /// — an explicit binding if one exists, otherwise the capability's
    /// default target (§4.3).
    /// </summary>
    [HttpGet("bindings/{tenantId}/{capability}")]
    public async Task<IActionResult> GetBinding(string tenantId, string capability, CancellationToken cancellationToken)
    {
        var binding = await _tenantBindingStore.GetAsync(tenantId, capability, cancellationToken);
        if (binding is not null)
        {
            return Ok(new BindingResponse(tenantId, capability, binding.TargetName, IsExplicit: true, binding.UpdatedAt, binding.UpdatedBy));
        }

        var defaultTarget = _targetCatalog.GetDefault(capability);
        if (defaultTarget is null)
        {
            return NotFound(new { message = $"No target is configured for capability '{capability}'." });
        }

        return Ok(new BindingResponse(tenantId, capability, defaultTarget.Name, IsExplicit: false, UpdatedAt: null, UpdatedBy: null));
    }

    /// <summary>
    /// Reassigns a tenant's capability to a different target — the
    /// tenant-editable half of §7.2. The submitted name is validated
    /// against the target catalog before it is ever persisted; an unknown
    /// name is rejected with <c>400</c>, never silently stored (same rule
    /// as every other "resolve against a registry, never guess" path in
    /// this codebase, e.g. storage provider resolution).
    /// </summary>
    [HttpPut("bindings/{tenantId}/{capability}")]
    public async Task<IActionResult> UpdateBinding(
        string tenantId, string capability, [FromBody] UpdateBindingRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.TargetName))
        {
            return BadRequest(new { message = "A non-empty 'targetName' is required." });
        }

        if (!_targetCatalog.TryGet(capability, request.TargetName, out _))
        {
            return BadRequest(new
            {
                message = $"'{request.TargetName}' is not a registered distribution target for capability '{capability}'.",
            });
        }

        var binding = new DistributionTenantBinding(
            tenantId, capability, request.TargetName, DateTimeOffset.UtcNow, UpdatedBy: "admin");
        await _tenantBindingStore.UpsertAsync(binding, cancellationToken);

        return Ok(new BindingResponse(tenantId, capability, binding.TargetName, IsExplicit: true, binding.UpdatedAt, binding.UpdatedBy));
    }

    private static TargetResponse ToTargetResponse(DistributionTarget target)
        => new(
            target.Name,
            target.Capability,
            target.Endpoint.ToString(),
            target.AuthMode.ToString(),
            string.IsNullOrEmpty(target.ServiceToken) ? string.Empty : "****",
            target.IsDefault,
            (int)target.CallTimeout.TotalSeconds);
}

public sealed record TargetResponse(
    string Name,
    string Capability,
    string Endpoint,
    string AuthMode,
    string ServiceToken,
    bool IsDefault,
    int CallTimeoutSeconds);

public sealed record BindingResponse(
    string TenantId,
    string Capability,
    string TargetName,
    bool IsExplicit,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

public sealed record UpdateBindingRequest(string TargetName);
