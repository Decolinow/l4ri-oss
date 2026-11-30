using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant placeholders (named values substituted into prompts) and the read-only catalogue of system and runtime placeholders. Requires
/// <c>lari.agents.manage</c> and a tenant claim (401 without it). Names are matched without regard to case.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.AgentsManage)]
[RequireTenantClaim]
[Route("api/admin/placeholders")]
public sealed class PlaceholdersAdminController : ControllerBase
{
    private readonly IPlaceholderRegistry _registry;
    private readonly IReadOnlyList<IRuntimePlaceholderProvider> _runtimeProviders;

    /// <summary>Builds the controller.</summary>
    /// <param name="registry">Store of the tenant-defined placeholders.</param>
    /// <param name="runtimeProviders">Providers of runtime placeholders, listed read-only in the catalogue (snapshotted at construction).</param>
    public PlaceholdersAdminController(
        IPlaceholderRegistry registry,
        IEnumerable<IRuntimePlaceholderProvider> runtimeProviders)
    {
        _registry = registry;
        _runtimeProviders = runtimeProviders.ToArray();
    }

    /// <summary><c>GET api/admin/placeholders</c>: the placeholders the registry holds for the caller's tenant (including shared ones with no tenant), ordered by name.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with an array of <c>{ name, description, source, value, toolName, toolArguments, defaultValue, tenantId, isShared }</c>.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var definitions = await _registry.ListAsync(TenantId, cancellationToken);
        return Ok(definitions
            .OrderBy(definition => definition.Name)
            .Select(ToResponse));
    }

    /// <summary><c>GET api/admin/placeholders/reserved-names</c>: the names a tenant placeholder cannot use (the system names, ordered). Names starting with <c>defaultAgent.</c> are reserved too but are not listed.</summary>
    /// <returns>200 with an array of names.</returns>
    [HttpGet("reserved-names")]
    public IActionResult ListReservedNames()
        => Ok(PlaceholderValidation.ReservedSystemNames.OrderBy(name => name));

    /// <summary><c>GET api/admin/placeholders/catalog</c>: everything usable in a prompt, in three groups.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// 200 <c>{ registered, system, runtime }</c>: the tenant's registered placeholders, the built-in system placeholders, and the runtime placeholders the
    /// providers can resolve (first descriptor per name); the last two are read-only (<c>isReadOnly</c>).
    /// </returns>
    [HttpGet("catalog")]
    public async Task<IActionResult> ListCatalog(CancellationToken cancellationToken)
    {
        var definitions = await _registry.ListAsync(TenantId, cancellationToken);
        var runtime = _runtimeProviders
            .SelectMany(provider => provider.Descriptors
                .Where(descriptor => provider.CanResolve(descriptor.Name)))
            .GroupBy(descriptor => descriptor.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => ToReadOnlyResponse(item, "Runtime"))
            .ToArray();

        return Ok(new
        {
            registered = definitions
                .OrderBy(definition => definition.Name)
                .Select(ToResponse)
                .ToArray(),
            system = PlaceholderValidation.SystemDefinitions
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item => ToReadOnlyResponse(item, "System"))
                .ToArray(),
            runtime
        });
    }

    /// <summary><c>POST api/admin/placeholders</c>: creates a tenant placeholder. Requires <c>lari.agents.manage</c>.</summary>
    /// <param name="request">The definition; text fields are trimmed and blanks become <c>null</c> (arguments default to <c>{}</c>).</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// 201 with the placeholder. 409 when the tenant already has one with that name; 400 <c>{ message }</c> when the name is blank or reserved, or the source
    /// lacks what it needs (a value for fixed and environment sources, a tool name for tool results).
    /// </returns>
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] SavePlaceholderRequest request,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        var existing = await _registry.ListAsync(TenantId, cancellationToken);
        if (existing.Any(definition =>
                definition.TenantId == TenantId
                && definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return Conflict(new { message = $"A placeholder '{name}' already exists in this tenant." });
        }

        try
        {
            var definition = ToDefinition(name, request);
            await _registry.UpsertAsync(definition, cancellationToken);
            return CreatedAtAction(nameof(List), ToResponse(definition));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>PUT api/admin/placeholders/{name}</c>: replaces a tenant placeholder (the name in the route wins over the body). Requires <c>lari.agents.manage</c>.</summary>
    /// <param name="name">Name of the placeholder.</param>
    /// <param name="request">The new definition.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the placeholder; 404 when the tenant has none with that name; 400 <c>{ message }</c> for an invalid definition.</returns>
    [HttpPut("{name}")]
    public async Task<IActionResult> Update(
        string name,
        [FromBody] SavePlaceholderRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await _registry.ListAsync(TenantId, cancellationToken);
        if (!existing.Any(definition =>
                definition.TenantId == TenantId
                && definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return NotFound();
        }

        try
        {
            var definition = ToDefinition(name, request);
            await _registry.UpsertAsync(definition, cancellationToken);
            return Ok(ToResponse(definition));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/placeholders/{name}</c>: removes a tenant placeholder. Requires <c>lari.agents.manage</c>.</summary>
    /// <param name="name">Name of the placeholder.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>204 on success; 404 when there was nothing to remove.</returns>
    [HttpDelete("{name}")]
    public async Task<IActionResult> Delete(string name, CancellationToken cancellationToken)
        => await _registry.RemoveAsync(name, TenantId, cancellationToken)
            ? NoContent()
            : NotFound();

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private PlaceholderDefinition ToDefinition(string name, SavePlaceholderRequest request)
        => new()
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            Source = request.Source,
            Value = string.IsNullOrWhiteSpace(request.Value) ? null : request.Value.Trim(),
            ToolName = string.IsNullOrWhiteSpace(request.ToolName) ? null : request.ToolName.Trim(),
            ToolArguments = string.IsNullOrWhiteSpace(request.ToolArguments) ? "{}" : request.ToolArguments.Trim(),
            DefaultValue = string.IsNullOrWhiteSpace(request.DefaultValue) ? null : request.DefaultValue.Trim(),
            TenantId = TenantId
        };

    private static object ToResponse(PlaceholderDefinition definition)
        => new
        {
            definition.Name,
            definition.Description,
            definition.Source,
            definition.Value,
            definition.ToolName,
            definition.ToolArguments,
            definition.DefaultValue,
            definition.TenantId,
            isShared = string.IsNullOrWhiteSpace(definition.TenantId)
        };

    private static object ToReadOnlyResponse(PlaceholderDescriptor descriptor, string source)
        => new
        {
            descriptor.Name,
            descriptor.Description,
            descriptor.OwnerModule,
            Source = source,
            isReadOnly = true
        };
}

/// <summary>Body of create and update for a placeholder.</summary>
/// <param name="Name">Placeholder name; trimmed, must not be blank or reserved. On update the route name is used instead.</param>
/// <param name="Description">Optional description.</param>
/// <param name="Source">Where the value comes from (fixed, environment variable, tool result, ...).</param>
/// <param name="Value">The fixed value, or the environment variable name; required for those sources.</param>
/// <param name="ToolName">Tool whose result is the value; required for the tool-result source.</param>
/// <param name="ToolArguments">JSON arguments for the tool; blank means <c>{}</c>.</param>
/// <param name="DefaultValue">Value used when the source yields nothing.</param>
public sealed record SavePlaceholderRequest(
    string Name,
    string? Description,
    PlaceholderSourceKind Source,
    string? Value,
    string? ToolName,
    string? ToolArguments,
    string? DefaultValue);
