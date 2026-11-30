using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Returns the tenant's enabled backend modules to the authenticated frontend
/// host. This is intentionally separate from the administrator module API:
/// route discovery must work for every authenticated user, while changing
/// enablement remains administrator-only.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/modules")]
public sealed class ModulesController(
    IModuleRegistry moduleRegistry,
    IModuleEnablementStore enablementStore) : ControllerBase
{
    /// <summary>
    /// <c>GET api/modules/enabled</c>. Lists the names of the wired modules the caller's tenant has enabled. Open
    /// to any authenticated user with a tenant claim (<c>401</c> otherwise). Modules without a stored enablement
    /// record are not listed.
    /// </summary>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>200</c> with a JSON array of module names.</returns>
    [HttpGet("enabled")]
    public async Task<IActionResult> ListEnabled(CancellationToken cancellationToken)
    {
        var enabledNames = (await enablementStore.ListAsync(TenantId, cancellationToken))
            .Where(record => record.IsEnabled)
            .Select(record => record.ModuleName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var enabledModules = moduleRegistry.ListRegistered()
            .Where(module => enabledNames.Contains(module.Name))
            .Select(module => module.Name)
            .ToArray();

        return Ok(enabledModules);
    }

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
}
