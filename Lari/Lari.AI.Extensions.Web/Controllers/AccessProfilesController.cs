using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Custom access profiles (named sets of permissions) and the permission catalogue the console builds them from. Everything here needs
/// <c>lari.profiles.manage</c>; what a caller may put in a profile, edit or assign is decided by <see cref="AccessProfileService"/> from the
/// caller's own permissions, never from the request.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.ProfilesManage)]
[RequireTenantClaim]
[Route("api/admin")]
public sealed class AccessProfilesController(AccessProfileService access, IPermissionCatalog catalog) : ControllerBase
{
    // The RequireTenantClaimActionFilter answers 401 before any action runs without the claim; there is no default tenant.
    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId)
        ?? throw new InvalidOperationException("The principal has no tenant claim.");

    /// <summary>The permission catalogue of the tenant, with <c>grantable</c> computed for the caller. Never cached: it depends on the caller.</summary>
    [HttpGet("permissions")]
    [AgentManagersMayRead]
    public async Task<IActionResult> Permissions(CancellationToken cancellationToken)
    {
        var caller = AccessCaller.FromPrincipal(User);
        var snapshot = await catalog.GetAsync(TenantId, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            areas = snapshot.Areas.Select(area => new
            {
                id = area.Id,
                label = area.Label,
                order = area.Order,
                permissions = area.Permissions.Select(entry => ToEntry(entry, AccessGrantRules.RefusalReason(caller, entry.Id, snapshot)))
            }),
            hostLevel = snapshot.HostLevel.Select(entry => ToEntry(entry, "host_level"))
        });
    }

    /// <summary>
    /// <c>GET api/admin/access-profiles</c>: every access profile of the caller's tenant (built-in and custom) with its user count, plus the
    /// tenant limits. Requires <c>lari.profiles.manage</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 <c>{ items, limits: { maxProfiles, maxPerUser } }</c>; each item is the wire shape of <see cref="AccessResponses.ToResponse"/>.</returns>
    [HttpGet("access-profiles")]
    [AgentManagersMayRead]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var views = await access.ListAsync(TenantId, cancellationToken);
        return Ok(new
        {
            items = views.Select(view => AccessResponses.ToResponse(view.Profile, view.UserCount)),
            limits = new
            {
                maxProfiles = AccessProfileLimits.MaxProfilesPerTenant,
                maxPerUser = AccessProfileLimits.MaxProfilesPerUser
            }
        });
    }

    /// <summary><c>GET api/admin/access-profiles/{id}</c>: one profile with its user count. Requires <c>lari.profiles.manage</c>.</summary>
    /// <param name="id">Identifier of the profile.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the profile; 404 <c>profile_not_found</c> when it does not exist in the tenant.</returns>
    [HttpGet("access-profiles/{id}")]
    [AgentManagersMayRead]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        var result = await access.GetAsync(TenantId, id, cancellationToken);
        return result.Succeeded
            ? Ok(AccessResponses.ToResponse(result.Value!.Profile, result.Value.UserCount))
            : AccessResponses.ToActionResult(result.Failure!);
    }

    /// <summary>
    /// <c>POST api/admin/access-profiles</c>: creates a custom profile (body limited to 32 KiB). Requires <c>lari.profiles.manage</c>; the caller
    /// can only put permissions in the profile that they may grant themselves.
    /// </summary>
    /// <param name="request">Name, description and permission ids of the new profile.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// 201 with the profile (Location points at <see cref="Get"/>). Refusals: 400 for an invalid input (<c>invalid_name</c>, <c>reserved_name</c>,
    /// <c>too_many_permissions</c>, unknown body members), 403 <c>grant_not_allowed</c>, 409 <c>profile_limit_reached</c> or <c>name_taken</c>.
    /// </returns>
    [HttpPost("access-profiles")]
    [RequestSizeLimit(AccessProfileLimits.MaxRequestBodyBytes)]
    public async Task<IActionResult> Create(
        [FromBody] CreateAccessProfileRequest request,
        CancellationToken cancellationToken)
    {
        var result = await access.CreateAsync(
            AccessCaller.FromPrincipal(User),
            new AccessProfileInput(request.Name, request.Description, request.Permissions),
            cancellationToken);
        return result.Succeeded
            ? CreatedAtAction(nameof(Get), new { id = result.Value!.Id }, AccessResponses.ToResponse(result.Value, userCount: 0))
            : AccessResponses.ToActionResult(result.Failure!);
    }

    /// <summary>
    /// <c>PUT api/admin/access-profiles/{id}</c>: replaces the definition of a custom profile (body limited to 32 KiB). Requires
    /// <c>lari.profiles.manage</c>; the <c>version</c> the client read is mandatory (optimistic concurrency).
    /// </summary>
    /// <param name="id">Identifier of the profile.</param>
    /// <param name="request">The whole new definition and the version the client read.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// 200 with the updated profile. Refusals: 400 <c>version_required</c> or an invalid input, 403 <c>profile_more_powerful</c> or
    /// <c>grant_not_allowed</c>, 404 <c>profile_not_found</c>, 409 <c>builtin_read_only</c>, <c>version_conflict</c> (the body carries the current profile) or <c>name_taken</c>.
    /// </returns>
    [HttpPut("access-profiles/{id}")]
    [RequestSizeLimit(AccessProfileLimits.MaxRequestBodyBytes)]
    public async Task<IActionResult> Update(
        string id,
        [FromBody] UpdateAccessProfileRequest request,
        CancellationToken cancellationToken)
    {
        var result = await access.UpdateAsync(
            AccessCaller.FromPrincipal(User),
            id,
            new AccessProfileInput(request.Name, request.Description, request.Permissions, request.Version),
            cancellationToken);
        if (!result.Succeeded)
        {
            return AccessResponses.ToActionResult(result.Failure!);
        }

        var view = await access.GetAsync(TenantId, result.Value!.Id, cancellationToken);
        return Ok(AccessResponses.ToResponse(result.Value, view.Value?.UserCount));
    }

    /// <summary><c>DELETE api/admin/access-profiles/{id}</c>: deletes a custom profile. Requires <c>lari.profiles.manage</c>.</summary>
    /// <param name="id">Identifier of the profile.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// 204 on success. Refusals: 403 <c>profile_more_powerful</c>, 404 <c>profile_not_found</c>, 409 <c>builtin_read_only</c> or
    /// <c>profile_in_use</c> (still referenced by users, agents or the registration defaults).
    /// </returns>
    [HttpDelete("access-profiles/{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var result = await access.DeleteAsync(AccessCaller.FromPrincipal(User), id, cancellationToken);
        return result.Succeeded ? NoContent() : AccessResponses.ToActionResult(result.Failure!);
    }

    /// <summary>
    /// <c>POST api/admin/access-profiles/{id}/clone</c>: copies a profile under the requested name (or a generated one); permissions the caller
    /// may not grant are left out. Requires <c>lari.profiles.manage</c>.
    /// </summary>
    /// <param name="id">Identifier of the profile to copy.</param>
    /// <param name="request">Optional body with the name of the copy.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>201 with the new profile plus <c>droppedPermissions</c> (the permissions left out); otherwise the failure of the service (for example 404 <c>profile_not_found</c>, 409 <c>name_taken</c>).</returns>
    [HttpPost("access-profiles/{id}/clone")]
    [RequestSizeLimit(AccessProfileLimits.MaxRequestBodyBytes)]
    public async Task<IActionResult> Clone(
        string id,
        [FromBody] CloneAccessProfileRequest? request,
        CancellationToken cancellationToken)
    {
        var result = await access.CloneAsync(AccessCaller.FromPrincipal(User), id, request?.Name, cancellationToken);
        if (!result.Succeeded)
        {
            return AccessResponses.ToActionResult(result.Failure!);
        }

        var body = AccessResponses.ToResponse(result.Value!.Profile, userCount: 0);
        body["droppedPermissions"] = result.Value.DroppedPermissions;
        return CreatedAtAction(nameof(Get), new { id = result.Value.Profile.Id }, body);
    }

    /// <summary><c>GET api/admin/access-profiles/{id}/usage</c>: the users and agents that reference a profile (first 50 of each, with totals) and whether it is a registration default. Requires <c>lari.profiles.manage</c>.</summary>
    /// <param name="id">Identifier of the profile.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the usage; 404 <c>profile_not_found</c>.</returns>
    [HttpGet("access-profiles/{id}/usage")]
    public async Task<IActionResult> Usage(string id, CancellationToken cancellationToken)
    {
        var result = await access.UsageAsync(TenantId, id, cancellationToken);
        return result.Succeeded ? Ok(result.Value) : AccessResponses.ToActionResult(result.Failure!);
    }

    // grantReason is null when the caller may grant the permission, otherwise why not (GrantRefusalReasons).
    private static object ToEntry(PermissionCatalogEntry entry, string? grantReason)
        => new
        {
            id = entry.Id,
            label = entry.Label,
            description = entry.Description,
            source = entry.Source,
            hostLevel = entry.HostLevel,
            governance = entry.Governance,
            grantable = grantReason is null,
            restrictedGrant = entry.RestrictedGrant,
            grantReason,
            declaredBy = entry.DeclaredBy
        };
}

/// <summary>Body of <c>POST api/admin/access-profiles</c>. Closed: an unknown member is a 400.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateAccessProfileRequest(string? Name, string? Description, IReadOnlyList<string>? Permissions);

/// <summary>Body of <c>PUT api/admin/access-profiles/{id}</c>: the whole definition and the <c>version</c> the client read. Closed.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateAccessProfileRequest(string? Name, string? Description, IReadOnlyList<string>? Permissions, long? Version);

/// <summary>Body of <c>POST api/admin/access-profiles/{id}/clone</c>. Closed.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CloneAccessProfileRequest(string? Name = null);
