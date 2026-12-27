using Lari.AI.Extensions.Web;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// host-global (not tenant-scoped)
/// CRUD for embedding pricing overrides. Previously
/// <c>EmbeddingPricing:Overrides</c> was config-file-only; this lets an admin
/// change pricing without editing config or restarting the host. Validation
/// mirrors <c>EmbeddingPricingBinder</c>: provider/model required, price must
/// be a non-negative number, currency defaults to <c>USD</c>.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[Route("api/admin/embedding-pricing/overrides")]
public sealed class EmbeddingPricingOverridesAdminController : ControllerBase
{
    private readonly IEmbeddingPricingOverrideStore? _overrides;
    private readonly ISecurityAuditStore? _audit;
    private readonly IPricingOverrideCache? _cache;

    /// <summary>Builds the controller.</summary>
    /// <param name="overrides">Host-wide override store; when <c>null</c> every action answers 503.</param>
    /// <param name="audit">Optional security audit store; without it changes are not audited.</param>
    /// <param name="cache">Optional price-override cache; when set it is invalidated after a change.</param>
    public EmbeddingPricingOverridesAdminController(
        IEmbeddingPricingOverrideStore? overrides = null,
        ISecurityAuditStore? audit = null,
        IPricingOverrideCache? cache = null)
    {
        _overrides = overrides;
        _audit = audit;
        _cache = cache;
    }

    /// <summary><c>GET api/admin/embedding-pricing/overrides</c>: every embedding price override of the host. Requires <c>lari.billing.manage</c>.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the overrides; 503 when no override store is registered.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        return Ok(await _overrides.ListAsync(cancellationToken));
    }

    /// <summary><c>GET api/admin/embedding-pricing/overrides/{id}</c>: one override by id. Requires <c>lari.billing.manage</c>.</summary>
    /// <param name="id">Identifier of the override.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the override; 404 when it does not exist; 503 when no override store is registered.</returns>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        return await _overrides.GetAsync(id, cancellationToken) is { } pricingOverride
            ? Ok(pricingOverride)
            : NotFound();
    }

    /// <summary>
    /// <c>POST api/admin/embedding-pricing/overrides</c>: creates an override. Requires <c>lari.billing.manage</c> and the host-level
    /// <c>HostPricingManage</c> policy (<c>lari.tenants.manage</c>). Currency defaults to <c>USD</c>; the change is audited.
    /// </summary>
    /// <param name="request">Provider, model, price per 1M tokens and optional currency.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// 201 with the override. 400 when the provider or model is missing, the price is negative or the currency is longer than 8 characters; 409 <c>{ message }</c>
    /// when an override for the same provider and model (case-insensitive) already exists; 403 without the host policy; 503 when no store is registered.
    /// </returns>
    [Authorize(Policy = LariAuthorizationPolicyNames.HostPricingManage)]
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] SaveEmbeddingPricingOverrideRequest request,
        CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();

        var validation = Validate(request);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        var existing = await _overrides.ListAsync(cancellationToken);
        if (existing.Any(pricingOverride =>
                pricingOverride.Provider.Equals(request.Provider.Trim(), StringComparison.OrdinalIgnoreCase)
                && pricingOverride.ModelName.Equals(request.ModelName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return Conflict(new
            {
                message = "An override for this provider and model already exists."
            });
        }

        var pricingOverride = new EmbeddingPricingOverride(
            Guid.CreateVersion7(),
            request.Provider.Trim(),
            request.ModelName.Trim(),
            request.PricePer1M,
            string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim().ToUpperInvariant(),
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown");
        await _overrides.UpsertAsync(pricingOverride, cancellationToken);
        _cache?.Invalidate();
        await PricingOverrideAudit.RecordAsync(_audit, User, SecurityAuditAction.PricingOverrideSet, "Set", pricingOverride, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = pricingOverride.Id }, pricingOverride);
    }

    /// <summary>
    /// <c>PUT api/admin/embedding-pricing/overrides/{id}</c>: replaces provider, model, price and currency of an override (the stored per-unit
    /// input price is kept in step). Requires <c>lari.billing.manage</c> and the <c>HostPricingManage</c> policy; the change is audited.
    /// </summary>
    /// <param name="id">Identifier of the override.</param>
    /// <param name="request">The new values.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the updated override; 400 for the validation failures of create; 409 <c>{ message }</c> for a duplicate of another override; 404 when it does not exist; 403 without the host policy; 503 when no store is registered.</returns>
    [Authorize(Policy = LariAuthorizationPolicyNames.HostPricingManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(
        Guid id,
        [FromBody] SaveEmbeddingPricingOverrideRequest request,
        CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();

        var validation = Validate(request);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        var existing = await _overrides.GetAsync(id, cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        var duplicate = (await _overrides.ListAsync(cancellationToken))
            .Any(pricingOverride =>
                pricingOverride.Id != id
                && pricingOverride.Provider.Equals(request.Provider.Trim(), StringComparison.OrdinalIgnoreCase)
                && pricingOverride.ModelName.Equals(request.ModelName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            return Conflict(new
            {
                message = "An override for this provider and model already exists."
            });
        }

        var updated = existing with
        {
            Provider = request.Provider.Trim(),
            ModelName = request.ModelName.Trim(),
            PricePer1M = request.PricePer1M,
            // Keep the generalised input price in step so an override edited here is not shadowed by a stale copy.
            UnitPrices = existing.UnitPrices is null
                ? null
                : new Dictionary<string, decimal>(existing.UnitPrices)
                {
                    [Lari.AI.Core.Billing.Catalog.PricingUnits.Per1MInputTokens] = request.PricePer1M
                },
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim().ToUpperInvariant(),
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
        };
        await _overrides.UpsertAsync(updated, cancellationToken);
        _cache?.Invalidate();
        await PricingOverrideAudit.RecordAsync(_audit, User, SecurityAuditAction.PricingOverrideSet, "Updated", updated, cancellationToken);
        return Ok(updated);
    }

    /// <summary>
    /// <c>DELETE api/admin/embedding-pricing/overrides/{id}</c>: removes an override so the model reverts to its table price. Requires
    /// <c>lari.billing.manage</c> and the <c>HostPricingManage</c> policy; the removal is audited.
    /// </summary>
    /// <param name="id">Identifier of the override.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>204 on success; 404 when it does not exist; 403 without the host policy; 503 when no store is registered.</returns>
    [Authorize(Policy = LariAuthorizationPolicyNames.HostPricingManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        var existing = await _overrides.GetAsync(id, cancellationToken);
        if (existing is null || !await _overrides.DeleteAsync(id, cancellationToken)) return NotFound();
        _cache?.Invalidate();
        await PricingOverrideAudit.RecordAsync(_audit, User, SecurityAuditAction.PricingOverrideRemoved, "Reverted to the table price:", existing, cancellationToken);
        return NoContent();
    }

    private ObjectResult StoreUnavailable()
        => Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Embedding pricing overrides are unavailable.",
            detail: "The host has not registered an embedding pricing override store.");

    private static string? Validate(SaveEmbeddingPricingOverrideRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Provider))
        {
            return "Provide the provider.";
        }

        if (string.IsNullOrWhiteSpace(request.ModelName))
        {
            return "Provide the model name.";
        }

        if (request.PricePer1M < 0)
        {
            return "PricePer1M must not be negative.";
        }

        if (request.Currency is { Length: > 8 })
        {
            return "Currency must be at most 8 characters.";
        }

        return null;
    }
}

/// <summary>Body of create and update for an embedding price override.</summary>
/// <param name="Provider">Provider name; required, trimmed.</param>
/// <param name="ModelName">Model id; required, trimmed.</param>
/// <param name="PricePer1M">Price per one million input tokens; must not be negative.</param>
/// <param name="Currency">Currency code, at most 8 characters; blank or omitted means <c>USD</c>.</param>
public sealed record SaveEmbeddingPricingOverrideRequest(
    string Provider,
    string ModelName,
    decimal PricePer1M,
    string? Currency = null);
