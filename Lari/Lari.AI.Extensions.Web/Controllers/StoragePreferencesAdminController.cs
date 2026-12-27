using Lari.AI.Api.Security;
using System.Security.Claims;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Lets an administrator override, per tenant and usage, which wired Storage
/// module a <c>IStorageUsageResolver</c> usage resolves to — additive
/// on top of the host binding/default precedence; the enablement gate always
/// applies, so an override can never silently resolve to a disabled provider.
/// See the storage usage-preference contract.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.SystemConfigure)]
[RequireTenantClaim]
[Route("api/admin/storage/preferences")]
public sealed class StoragePreferencesAdminController(
    IStoragePreferenceStore preferenceStore,
    IStorageProviderRegistry providerRegistry,
    IModuleRegistry moduleRegistry,
    IConfiguration configuration,
    StorageLayoutVerifier layoutVerifier) : ControllerBase
{
    private const int MaxUsageLength = 64;
    private const int MaxPreferences = 100;

    private static readonly TimeSpan LayoutReadTimeout = TimeSpan.FromSeconds(5);

    private static bool IsUsageName(string usage)
        => usage.Length <= MaxUsageLength
            && usage.Split('-').All(part => part.Length > 0 && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)));

    /// <summary>
    /// The layout of every wired provider, read-only: the effective base path, the tenant folder setting and whether it
    /// is on, and the state of the layout marker. Nothing is written and nothing is refused here; the values come from the
    /// operator's configuration and the marker of the store.
    /// </summary>
    [HttpGet("layout")]
    public async Task<IActionResult> ListLayout(CancellationToken cancellationToken)
        => Ok((await DescribeLayoutsAsync(cancellationToken)).Values.OrderBy(state => state.Provider, StringComparer.OrdinalIgnoreCase));

    private async Task<IReadOnlyDictionary<string, StorageLayoutState>> DescribeLayoutsAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LayoutReadTimeout);
        try
        {
            var states = await layoutVerifier.DescribeAsync(timeout.Token);
            return states.ToDictionary(state => state.Provider, StringComparer.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Dictionary<string, StorageLayoutState>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The usages an administrator can set a preference for: the ones the framework resolves, the ones the host binds in
    /// <c>Modules:storage:Bindings</c> and the ones this tenant already has a preference for. <c>provider</c> is what the
    /// host would resolve without a tenant override.
    /// </summary>
    [HttpGet("usages")]
    public async Task<IActionResult> ListUsages(CancellationToken cancellationToken)
    {
        var preferences = await preferenceStore.ListAsync(TenantId, cancellationToken);
        var rows = new Dictionary<string, UsageRow>(StringComparer.Ordinal);

        foreach (var known in StorageUsages.Known)
        {
            rows[known.Usage] = new UsageRow(known.DisplayName, known.Description, "known", known.DeprecatedAlias, known.WrittenBy, known.Default, known.Configurable, known.Reason);
        }

        foreach (var child in configuration.GetSection("Modules:storage:Bindings").GetChildren())
        {
            var usage = ToKebabCase(child.Key);
            if (usage.Length > 0 && !string.IsNullOrWhiteSpace(child.Value) && !rows.ContainsKey(usage))
            {
                rows[usage] = new UsageRow(usage, "Bound by the host configuration.", "binding", false, "Host code", StorageUsages.DefaultBehavior, true, null);
            }
        }

        foreach (var preference in preferences)
        {
            if (!rows.ContainsKey(preference.Usage))
            {
                rows[preference.Usage] = new UsageRow(preference.Usage, "Set by a tenant preference.", "preference", false, "Host code", StorageUsages.DefaultBehavior, true, null);
            }
        }

        var preferred = preferences.Select(preference => preference.Usage).ToHashSet(StringComparer.Ordinal);
        var layouts = await DescribeLayoutsAsync(cancellationToken);
        return Ok(rows
            .OrderBy(row => row.Key, StringComparer.Ordinal)
            .Select(row => new
            {
                usage = row.Key,
                displayName = row.Value.DisplayName,
                description = row.Value.Description,
                source = row.Value.Source,
                writtenBy = row.Value.WrittenBy,
                defaultBehavior = row.Value.Default,
                configurable = row.Value.Configurable,
                reason = row.Value.Reason,
                provider = row.Value.Configurable ? HostProvider(row.Key) : null,
                layout = row.Value.Configurable && layouts.TryGetValue(HostProvider(row.Key), out var layout) ? layout : null,
                hasPreference = preferred.Contains(row.Key),
                deprecatedAlias = row.Value.Deprecated
            }));
    }

    private sealed record UsageRow(
        string DisplayName,
        string Description,
        string Source,
        bool Deprecated,
        string WrittenBy,
        string Default,
        bool Configurable,
        string? Reason);

    private string HostProvider(string usage)
    {
        foreach (var name in new[] { usage }.Concat(StorageUsages.GetLegacyAliases(usage)))
        {
            var bound = configuration[$"Modules:storage:Bindings:{name}"]?.Trim();
            if (string.IsNullOrWhiteSpace(bound))
            {
                bound = configuration[$"Modules:storage:Bindings:{ToPascalCase(name)}"]?.Trim();
            }

            if (!string.IsNullOrWhiteSpace(bound))
            {
                return bound;
            }
        }

        var fallback = configuration["Modules:storage:DefaultProvider"]?.Trim();
        return string.IsNullOrWhiteSpace(fallback) ? StorageUsageResolver.DefaultProviderName : fallback;
    }

    private static string ToPascalCase(string usage)
        => string.Join(string.Empty, usage
            .Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static string ToKebabCase(string key)
    {
        key = key.Trim();
        if (key.Contains('-') || key.All(c => !char.IsUpper(c)))
        {
            return key.ToLowerInvariant();
        }

        var builder = new System.Text.StringBuilder();
        foreach (var c in key)
        {
            if (char.IsUpper(c) && builder.Length > 0)
            {
                builder.Append('-');
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    /// <summary>
    /// <c>GET api/admin/storage/preferences</c>. Lists the tenant's explicit storage provider preferences (not
    /// the host defaults; see the <c>usages</c> action for those).
    /// </summary>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>200</c> with an array of <c>{tenantId, usage, providerName, updatedAt,
    /// updatedBy}</c>.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var preferences = await preferenceStore.ListAsync(TenantId, cancellationToken);
        return Ok(preferences.Select(ToResponse));
    }

    /// <summary><c>GET api/admin/storage/preferences/{usage}</c>. Returns the tenant's preference for one usage.</summary>
    /// <param name="usage">Usage name from the route, matched as given.</param>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>200</c> with the preference; <c>404</c> when none is set.</returns>
    [HttpGet("{usage}")]
    public async Task<IActionResult> Get(string usage, CancellationToken cancellationToken)
    {
        var preference = await preferenceStore.GetAsync(TenantId, usage, cancellationToken);
        if (preference is null)
        {
            return NotFound(new { message = $"No storage preference set for usage '{usage}'." });
        }

        return Ok(ToResponse(preference));
    }

    /// <summary>
    /// Sets the tenant's preferred provider for <paramref name="usage"/>. Must
    /// name a wired Storage module — an unknown or disabled name is caught
    /// here for unknown names (disabled providers are still accepted, since
    /// the resolver's enablement gate — not this endpoint — is the single
    /// source of truth for whether a provider may actually be used). The usage is a
    /// kebab-case name of at most 64 characters and a tenant has at most 100
    /// preferences (<c>400</c> otherwise).
    /// </summary>
    [HttpPut("{usage}")]
    public async Task<IActionResult> Put(
        string usage,
        [FromBody] UpdateStoragePreferenceRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderName))
        {
            return BadRequest(new { message = "providerName is required." });
        }

        if (StorageUsages.Find(usage) is { Configurable: false } local)
        {
            return BadRequest(new { message = $"'{usage}' is a local storage area and cannot be bound to a provider: {local.Reason}" });
        }

        var module = StorageModules()
            .FirstOrDefault(candidate =>
                candidate.Name.Equals(request.ProviderName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (module is null || providerRegistry.TryGet(module.Name) is null)
        {
            return BadRequest(new
            {
                message = $"'{request.ProviderName}' is not a wired Storage module."
            });
        }

        if (!IsUsageName(usage))
        {
            return BadRequest(new { message = $"A usage is a kebab-case name of at most {MaxUsageLength} characters." });
        }

        var existing = await preferenceStore.ListAsync(TenantId, cancellationToken);
        if (existing.Count >= MaxPreferences && existing.All(preference => !preference.Usage.Equals(usage, StringComparison.Ordinal)))
        {
            return BadRequest(new { message = $"A tenant can set at most {MaxPreferences} storage preferences." });
        }

        var record = new StoragePreferenceRecord(
            TenantId,
            usage,
            module.Name,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown");

        await preferenceStore.UpsertAsync(record, cancellationToken);
        return Ok(ToResponse(record));
    }

    /// <summary>
    /// <c>DELETE api/admin/storage/preferences/{usage}</c>. Removes the tenant's preference so the usage falls
    /// back to the host binding or default.
    /// </summary>
    /// <param name="usage">Usage name from the route, matched as given.</param>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>204</c> when removed; <c>404</c> when none was set.</returns>
    [HttpDelete("{usage}")]
    public async Task<IActionResult> Delete(string usage, CancellationToken cancellationToken)
    {
        var deleted = await preferenceStore.DeleteAsync(TenantId, usage, cancellationToken);
        return deleted
            ? NoContent()
            : NotFound(new { message = $"No storage preference set for usage '{usage}'." });
    }

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private IReadOnlyList<ModuleDescriptor> StorageModules()
        => moduleRegistry.ListRegistered()
            .Where(module => module.Category == ModuleCategory.Storage)
            .OrderBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static object ToResponse(StoragePreferenceRecord record)
        => new
        {
            record.TenantId,
            record.Usage,
            record.ProviderName,
            record.UpdatedAt,
            record.UpdatedBy,
        };
}

/// <summary>Request body of <c>PUT api/admin/storage/preferences/{usage}</c>.</summary>
/// <param name="ProviderName">Name of a wired Storage module with a registered provider (trimmed,
/// case-insensitive). Required: blank or unknown names are rejected with <c>400</c>.</param>
public sealed record UpdateStoragePreferenceRequest(string ProviderName);
