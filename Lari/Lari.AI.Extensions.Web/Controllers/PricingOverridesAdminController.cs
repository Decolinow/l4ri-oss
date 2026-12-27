using Lari.AI.Extensions.Web;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Host-wide CRUD for model price overrides of any kind (chat, embedding, image, speech, video, ...). An override
/// replaces the table price of one provider/model pair for every tenant of the host; only administrators write it, so
/// no tenant can change another tenant's cost. Each change is recorded in the security audit.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[Route("api/admin/pricing/overrides")]
public sealed class PricingOverridesAdminController : ControllerBase
{
    private readonly IEmbeddingPricingOverrideStore? _overrides;
    private readonly ISecurityAuditStore? _audit;
    private readonly IPricingOverrideCache? _cache;

    /// <summary>Builds the controller.</summary>
    /// <param name="overrides">Host-wide override store; when <c>null</c> every action answers 503.</param>
    /// <param name="audit">Optional security audit store; without it changes are not audited.</param>
    /// <param name="cache">Optional price-override cache; when set it is invalidated after a change.</param>
    public PricingOverridesAdminController(
        IEmbeddingPricingOverrideStore? overrides = null,
        ISecurityAuditStore? audit = null,
        IPricingOverrideCache? cache = null)
    {
        _overrides = overrides;
        _audit = audit;
        _cache = cache;
    }

    /// <summary><c>GET api/admin/pricing/overrides</c>: every price override of the host, of any kind. Requires <c>lari.billing.manage</c>.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the overrides; 503 when no override store is registered.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => _overrides is null ? StoreUnavailable() : Ok(await _overrides.ListAsync(cancellationToken));

    /// <summary><c>GET api/admin/pricing/overrides/{id}</c>: one override by id. Requires <c>lari.billing.manage</c>.</summary>
    /// <param name="id">Identifier of the override.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the override; 404 when it does not exist; 503 when no override store is registered.</returns>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        return await _overrides.GetAsync(id, cancellationToken) is { } found ? Ok(found) : NotFound();
    }

    /// <summary>
    /// <c>POST api/admin/pricing/overrides</c>: creates an override. Requires <c>lari.billing.manage</c> and the host-level
    /// <c>HostPricingManage</c> policy (<c>lari.tenants.manage</c>); the change is audited.
    /// </summary>
    /// <param name="request">The override, validated by <see cref="PricingOverrideValidator.Validate"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>201 with the override. 400 <c>{ message }</c> for an invalid request; 409 <c>{ message }</c> when an override for the same provider and model (case-insensitive) already exists; 403 without the host policy; 503 when no store is registered.</returns>
    [Authorize(Policy = LariAuthorizationPolicyNames.HostPricingManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SavePricingOverrideRequest request, CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        if (PricingOverrideValidator.Validate(request) is { } problem) return BadRequest(new { message = problem });

        var existing = await _overrides.ListAsync(cancellationToken);
        if (existing.Any(item => SamePair(item, request)))
        {
            return Conflict(new { message = "An override for this provider and model already exists. Edit it instead." });
        }

        var created = PricingOverrideValidator.ToOverride(Guid.CreateVersion7(), request, UserName(), DateTimeOffset.UtcNow);
        await _overrides.UpsertAsync(created, cancellationToken);
        _cache?.Invalidate();
        await AuditAsync(SecurityAuditAction.PricingOverrideSet, "Set", created, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    /// <summary>
    /// <c>PUT api/admin/pricing/overrides/{id}</c>: replaces an override. Requires <c>lari.billing.manage</c> and the <c>HostPricingManage</c> policy; the change is audited.
    /// </summary>
    /// <param name="id">Identifier of the override.</param>
    /// <param name="request">The new override, validated by <see cref="PricingOverrideValidator.Validate"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the updated override; 400 <c>{ message }</c> for an invalid request; 409 <c>{ message }</c> for a duplicate of another override; 404 when it does not exist; 403 without the host policy; 503 when no store is registered.</returns>
    [Authorize(Policy = LariAuthorizationPolicyNames.HostPricingManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] SavePricingOverrideRequest request, CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        if (PricingOverrideValidator.Validate(request) is { } problem) return BadRequest(new { message = problem });
        if (await _overrides.GetAsync(id, cancellationToken) is null) return NotFound();
        if ((await _overrides.ListAsync(cancellationToken)).Any(item => item.Id != id && SamePair(item, request)))
        {
            return Conflict(new { message = "An override for this provider and model already exists." });
        }

        var updated = PricingOverrideValidator.ToOverride(id, request, UserName(), DateTimeOffset.UtcNow);
        await _overrides.UpsertAsync(updated, cancellationToken);
        _cache?.Invalidate();
        await AuditAsync(SecurityAuditAction.PricingOverrideSet, "Updated", updated, cancellationToken);
        return Ok(updated);
    }

    /// <summary>Reverts the model to its table price (the provider table, then the bundled catalog).</summary>
    [Authorize(Policy = LariAuthorizationPolicyNames.HostPricingManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (_overrides is null) return StoreUnavailable();
        var existing = await _overrides.GetAsync(id, cancellationToken);
        if (existing is null || !await _overrides.DeleteAsync(id, cancellationToken)) return NotFound();
        _cache?.Invalidate();
        await AuditAsync(SecurityAuditAction.PricingOverrideRemoved, "Reverted to the table price:", existing, cancellationToken);
        return NoContent();
    }

    private static bool SamePair(EmbeddingPricingOverride item, SavePricingOverrideRequest request)
        => item.Provider.Equals(request.Provider.Trim(), StringComparison.OrdinalIgnoreCase)
            && item.ModelName.Equals(request.ModelName.Trim(), StringComparison.OrdinalIgnoreCase);

    private string UserName() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";

    private Task AuditAsync(SecurityAuditAction action, string verb, EmbeddingPricingOverride value, CancellationToken cancellationToken)
        => PricingOverrideAudit.RecordAsync(_audit, User, action, verb, value, cancellationToken);

    private ObjectResult StoreUnavailable()
        => Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Price overrides are unavailable.",
            detail: "The host has not registered a pricing override store.");
}

/// <summary>A price override to create or replace. <c>Prices</c> is keyed by the catalog price units (<c>per_1m_input_tokens</c>, <c>per_image</c>, ...).</summary>
public sealed record SavePricingOverrideRequest(
    string Provider,
    string ModelName,
    string Kind,
    string? Currency,
    string Note,
    Dictionary<string, decimal>? Prices,
    List<SavePricingOverrideTier>? Tiers = null);

/// <summary>Long-context rates that apply once the prompt reaches <c>MinimumPromptTokens</c>.</summary>
public sealed record SavePricingOverrideTier(long MinimumPromptTokens, Dictionary<string, decimal>? Prices);

/// <summary>Validation and mapping of a <see cref="SavePricingOverrideRequest"/>.</summary>
public static class PricingOverrideValidator
{
    /// <summary>Highest accepted price for a per-million-token unit.</summary>
    public const decimal MaxTokenPricePer1M = 10_000m;
    /// <summary>Highest accepted price for any other unit.</summary>
    public const decimal MaxUnitPrice = 100_000m;
    /// <summary>Most decimal places a price may have.</summary>
    public const int MaxDecimals = 6;

    private static readonly HashSet<string> TokenUnits = new(StringComparer.Ordinal)
    {
        PricingUnits.Per1MInputTokens, PricingUnits.Per1MOutputTokens, PricingUnits.Per1MCacheReadTokens,
        PricingUnits.Per1MCacheWriteTokens, PricingUnits.Per1MCacheWrite1hTokens
    };

    /// <summary>The first problem found, or <c>null</c> when the request is valid.</summary>
    public static string? Validate(SavePricingOverrideRequest? request)
    {
        if (request is null) return "Provide the price override.";
        if (string.IsNullOrWhiteSpace(request.Provider) || request.Provider.Trim().Length > 200) return "Provide the provider (up to 200 characters).";
        if (string.IsNullOrWhiteSpace(request.ModelName) || request.ModelName.Trim().Length > 200) return "Provide the model id (up to 200 characters).";
        if (string.IsNullOrWhiteSpace(request.Kind) || !PricingKinds.All.Contains(request.Kind)) return $"Kind must be one of: {string.Join(", ", PricingKinds.All.Order())}.";
        if (string.IsNullOrWhiteSpace(request.Note)) return "Explain why the price is overridden (note).";
        if (request.Note.Trim().Length > 500) return "The note must be at most 500 characters.";
        if (request.Currency is { } currency && !string.IsNullOrWhiteSpace(currency)
            && (currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter)))
        {
            return "Currency must be a three-letter ISO code such as USD.";
        }

        var prices = request.Prices;
        if (prices is null || prices.Count == 0) return "Provide at least one price.";
        if (ValidatePrices(prices, "price") is { } priceProblem) return priceProblem;

        // A unit the kind's cost formula cannot read would be stored and shown but never change a cost: refuse it.
        if (PricingKindUnits.Validate(request.Kind, prices.Keys) is { } unitProblem) return unitProblem;

        var isToken = request.Kind is PricingKinds.Chat or PricingKinds.Embedding;
        if (isToken && !prices.ContainsKey(PricingUnits.Per1MInputTokens)) return "Provide the input price per 1M tokens.";
        if (request.Kind == PricingKinds.Chat && !prices.ContainsKey(PricingUnits.Per1MOutputTokens)) return "Provide the output price per 1M tokens.";
        if (request.Kind == PricingKinds.Embedding && prices.ContainsKey(PricingUnits.Per1MOutputTokens))
        {
            return "An embedding model has no output price; remove it.";
        }

        if (request.Tiers is { Count: > 0 } tiers)
        {
            if (request.Kind != PricingKinds.Chat) return "Long-context tiers apply to chat models only.";
            var previous = 0L;
            foreach (var tier in tiers)
            {
                if (tier.MinimumPromptTokens <= previous) return "Tier thresholds must be positive and strictly increasing.";
                previous = tier.MinimumPromptTokens;
                if (tier.Prices is null || !tier.Prices.ContainsKey(PricingUnits.Per1MInputTokens) || !tier.Prices.ContainsKey(PricingUnits.Per1MOutputTokens))
                {
                    return "Each tier needs an input and an output price.";
                }

                if (tier.Prices.Keys.FirstOrDefault(unit => !TokenUnits.Contains(unit)) is { } nonToken)
                {
                    return $"Tier price '{nonToken}' is not a per-token unit.";
                }

                if (ValidatePrices(tier.Prices, "tier price") is { } tierProblem) return tierProblem;
            }
        }

        return null;
    }

    private static string? ValidatePrices(IReadOnlyDictionary<string, decimal> prices, string label)
    {
        foreach (var (unit, price) in prices)
        {
            if (!PricingUnits.All.Contains(unit)) return $"Unknown price unit '{unit}'. Known units: {string.Join(", ", PricingUnits.All.Order())}.";
            if (price < 0) return $"The {label} for {unit} must not be negative.";
            var max = unit.StartsWith("per_1m_", StringComparison.Ordinal) ? MaxTokenPricePer1M : MaxUnitPrice;
            if (price > max) return $"The {label} for {unit} must be at most {max}.";
            if (decimal.Round(price, MaxDecimals) != price) return $"The {label} for {unit} may have at most {MaxDecimals} decimals.";
        }

        return null;
    }

    /// <summary>Builds the stored override from a request that passed <see cref="Validate"/>.</summary>
    public static EmbeddingPricingOverride ToOverride(Guid id, SavePricingOverrideRequest request, string updatedBy, DateTimeOffset now)
    {
        var prices = new Dictionary<string, decimal>(request.Prices!, StringComparer.Ordinal);
        var tiers = request.Tiers is { Count: > 0 }
            ? request.Tiers.Select(tier => new PricingOverrideTier(tier.MinimumPromptTokens, new Dictionary<string, decimal>(tier.Prices!, StringComparer.Ordinal))).ToList()
            : null;
        return new EmbeddingPricingOverride(
            id,
            request.Provider.Trim(),
            request.ModelName.Trim(),
            prices.GetValueOrDefault(PricingUnits.Per1MInputTokens),
            string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim().ToUpperInvariant(),
            now,
            updatedBy,
            request.Kind,
            request.Note.Trim(),
            prices,
            tiers);
    }
}

/// <summary>Writes price override changes to the security audit (when an audit store is registered).</summary>
internal static class PricingOverrideAudit
{
    public static async Task RecordAsync(
        ISecurityAuditStore? audit,
        ClaimsPrincipal user,
        SecurityAuditAction action,
        string verb,
        EmbeddingPricingOverride value,
        CancellationToken cancellationToken)
    {
        if (audit is null) return;
        var prices = string.Join(", ", PricingOverrideMapping.Prices(value)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value.ToString(CultureInfo.InvariantCulture)}"));
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        await audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                user.FindFirstValue(LariClaimTypes.TenantId) ?? "host",
                userId,
                userId ?? "unknown",
                action,
                $"{verb} price override {value.Provider}/{value.ModelName} ({PricingOverrideMapping.KindOf(value)}, {value.Currency}): {prices}. Note: {value.Note}",
                DateTimeOffset.UtcNow),
            cancellationToken);
    }
}
