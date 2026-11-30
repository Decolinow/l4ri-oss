using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Host-global, read-only view of the price that is effective for every chat and embedding model of the bundled
/// catalog, and where it comes from: an operator override (the embedding price overrides, host-wide), the provider's
/// own table (live or seeded data, and the <c>Modules:&lt;module&gt;:Pricing</c> rows), or the bundled catalog. It uses the
/// lookup a run uses to price chat usage (<see cref="IPricingService"/>), which embedding models use too apart from the
/// built-in embedding fallback table (a catalog entry never reaches it); a price that is unknown is reported as <c>unknown</c>, never as zero.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[Route("api/admin/pricing/effective")]
public sealed class EffectivePricingAdminController : ControllerBase
{
    private const string OverrideSource = "override";
    private const string UnknownSource = "unknown";

    private readonly IPricingCatalog _catalog;
    private readonly IPricingService? _pricing;
    private readonly IEmbeddingPricingOverrideStore? _overrides;

    /// <summary>Builds the controller.</summary>
    /// <param name="catalog">The pricing catalog to enumerate; defaults to the bundled <c>PricingCatalog.Embedded</c>.</param>
    /// <param name="pricing">The pricing service a run uses; it must also implement <c>IPricingSourceService</c> or the action answers 503.</param>
    /// <param name="overrides">Optional store of the host-wide embedding price overrides.</param>
    public EffectivePricingAdminController(
        IPricingCatalog? catalog = null,
        IPricingService? pricing = null,
        IEmbeddingPricingOverrideStore? overrides = null)
    {
        _catalog = catalog ?? PricingCatalog.Embedded;
        _pricing = pricing;
        _overrides = overrides;
    }

    /// <summary>One item per chat or embedding entry of the catalog (verified or not).</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (_pricing is not IPricingSourceService sources)
        {
            return Problem(
                title: "Effective prices are unavailable",
                detail: "The registered pricing service does not report where a price comes from.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var overrides = _overrides is null ? [] : await _overrides.ListAsync(cancellationToken);
        var items = new List<object>();
        foreach (var info in _catalog.Providers)
        {
            var entries = _catalog.GetEntries(info.Provider)
                .Where(entry => entry.Kind is PricingKinds.Chat or PricingKinds.Embedding)
                .ToList();
            var overridden = entries.ToDictionary(
                entry => entry.Id,
                entry => entry.Kind == PricingKinds.Embedding
                    ? overrides.FirstOrDefault(candidate =>
                        candidate.ModelName.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)
                        && (candidate.Provider.Equals(info.Provider, StringComparison.OrdinalIgnoreCase)
                            || info.Aliases.Contains(candidate.Provider, StringComparer.OrdinalIgnoreCase)))
                    : null,
                StringComparer.OrdinalIgnoreCase);

            // One lookup per provider: the provider's price table is read once, however many models it lists.
            var resolutions = await sources.ResolveManyAsync(
                info.Provider,
                entries.Where(entry => overridden[entry.Id] is null).Select(entry => entry.Id).ToList(),
                cancellationToken);

            foreach (var entry in entries)
            {
                if (overridden[entry.Id] is { } match)
                {
                    items.Add(new
                    {
                        provider = info.Provider,
                        modelId = entry.Id,
                        source = OverrideSource,
                        currency = match.Currency,
                        inputPer1M = (decimal?)match.PricePer1M,
                        outputPer1M = (decimal?)null,
                        cacheReadPer1M = (decimal?)null,
                        cacheWritePer1M = (decimal?)null
                    });
                    continue;
                }

                var resolution = resolutions.GetValueOrDefault(entry.Id);
                items.Add(new
                {
                    provider = info.Provider,
                    modelId = entry.Id,
                    source = resolution?.Source ?? UnknownSource,
                    currency = resolution?.Pricing.Currency ?? info.Currency,
                    inputPer1M = resolution?.Pricing.PricePer1MInput,
                    outputPer1M = resolution?.Pricing.PricePer1MOutput,
                    cacheReadPer1M = resolution?.Pricing.PricePer1MCacheRead,
                    cacheWritePer1M = resolution?.Pricing.PricePer1MCacheWrite
                });
            }
        }

        return Ok(new { overridesScope = "host", items });
    }
}
