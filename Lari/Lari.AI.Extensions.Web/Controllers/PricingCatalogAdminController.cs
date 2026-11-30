using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Host-global, read-only view of the bundled public price catalog: how old each provider file is (so operators and
/// the admin UI can show that prices may be outdated) and the list prices themselves. The catalog is the default
/// price source; operator overrides and live provider prices take precedence over it.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[Route("api/admin/pricing/catalog")]
public sealed class PricingCatalogAdminController : ControllerBase
{
    private readonly IPricingCatalog _catalog;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Builds the controller.</summary>
    /// <param name="catalog">The catalog to expose; defaults to the bundled <c>PricingCatalog.Embedded</c>.</param>
    /// <param name="options">Billing options; <c>CatalogStaleAfterDays</c> decides when a provider file is stale. Defaults to a new <c>BillingOptions</c>.</param>
    /// <param name="time">Clock for the age calculation; defaults to <see cref="TimeProvider.System"/>.</param>
    public PricingCatalogAdminController(
        IPricingCatalog? catalog = null,
        BillingOptions? options = null,
        TimeProvider? time = null)
    {
        _catalog = catalog ?? PricingCatalog.Embedded;
        _options = options ?? new BillingOptions();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Freshness of the catalog: the newest and oldest <c>asOf</c> dates, the age and the stale flag per provider.</summary>
    [HttpGet]
    public IActionResult GetStatus()
    {
        var status = _catalog.GetStatus(Today(), _options.CatalogStaleAfterDays);
        return Ok(new
        {
            asOf = status.NewestAsOf.ToString("yyyy-MM-dd"),
            oldestAsOf = status.OldestAsOf.ToString("yyyy-MM-dd"),
            oldestAgeDays = status.OldestAgeDays,
            staleAfterDays = status.StaleAfterDays,
            isStale = status.IsStale,
            disclaimer = "Public list prices as of the stated dates. They may be outdated or differ from an invoice.",
            providers = status.Providers.Select(provider => new
            {
                provider = provider.Provider,
                asOf = provider.AsOf.ToString("yyyy-MM-dd"),
                ageDays = provider.AgeDays,
                isStale = provider.IsStale,
                entries = provider.EntryCount,
                verified = provider.VerifiedCount,
                unverified = provider.UnverifiedCount
            })
        });
    }

    /// <summary>The entries of one provider file (id, kind, status, prices, tiers, variants, source).</summary>
    [HttpGet("{provider}")]
    public IActionResult GetProvider(string provider)
    {
        var info = _catalog.Providers.FirstOrDefault(item =>
            item.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
            || item.Aliases.Contains(provider, StringComparer.OrdinalIgnoreCase));
        if (info is null) return NotFound();

        return Ok(new
        {
            provider = info.Provider,
            asOf = info.AsOf.ToString("yyyy-MM-dd"),
            currency = info.Currency,
            sources = info.Sources,
            entries = _catalog.GetEntries(info.Provider)
        });
    }

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
}
