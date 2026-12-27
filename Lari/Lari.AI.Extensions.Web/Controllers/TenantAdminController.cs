using Lari.AI.Api.Security;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Lari.AI.Extensions.Web.OAuthServer;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Host-level administration of the tenant catalog at <c>api/admin/tenants</c>: tenant list, create, update,
/// soft-delete, the tenant mode and the access of users in a target tenant. Requires the
/// <c>TenantCatalogManage</c> policy (the host-level <c>lari.tenants.manage</c> permission), so a plain tenant
/// administrator is refused. Every dependency is optional; missing ones fall back to in-memory stores, which is
/// only suitable for tests. Changes to tenants, the mode and access are written to the security audit store.
/// </summary>
[ApiController]
[Authorize(Policy = LariAuthorizationPolicyNames.TenantCatalogManage)]
[Route("api/admin/tenants")]
public sealed class TenantAdminController : ControllerBase
{
    private readonly ITenantStore _tenants;
    private readonly IGlobalSystemSettingsStore _globalSettings;
    private readonly ITenantMembershipStore _memberships;
    private readonly IUserAccessStore _users;
    private readonly ISecurityAuditStore _audit;
    private readonly Lari.AI.Runtime.Integrations.Mcp.OAuth.McpOAuthFlowService? _mcpOAuth;
    private readonly AccessProfileService _access;

    /// <summary>
    /// Creates the controller, substituting in-memory implementations for any dependency passed as <see
    /// langword="null"/>.
    /// </summary>
    /// <param name="tenants">Tenant catalog store.</param>
    /// <param name="globalSettings">Host-wide settings holding the tenant mode and the first tenant id.</param>
    /// <param name="memberships">Per-user tenant memberships.</param>
    /// <param name="users">User accounts and profiles per tenant.</param>
    /// <param name="audit">Security audit trail.</param>
    /// <param name="mcpOAuth">When present, OAuth tokens of a deleted tenant's MCP servers are revoked (best
    /// effort) and removed.</param>
    /// <param name="access">Access service; when <see langword="null"/> one is built from the memberships, users
    /// and audit store.</param>
    public TenantAdminController(
        ITenantStore? tenants = null,
        IGlobalSystemSettingsStore? globalSettings = null,
        ITenantMembershipStore? memberships = null,
        IUserAccessStore? users = null,
        ISecurityAuditStore? audit = null,
        Lari.AI.Runtime.Integrations.Mcp.OAuth.McpOAuthFlowService? mcpOAuth = null,
        AccessProfileService? access = null)
    {
        _mcpOAuth = mcpOAuth;
        _tenants = tenants ?? new InMemoryTenantStore();
        _globalSettings = globalSettings ?? new InMemoryGlobalSystemSettingsStore();
        _memberships = memberships ?? new InMemoryTenantMembershipStore();
        _users = users ?? new InMemoryUserAccessStore();
        _audit = audit ?? new InMemorySecurityAuditStore();
        _access = access ?? new AccessProfileService(
            memberships: _memberships,
            users: _users,
            audit: _audit);
    }

    /// <summary>
    /// <c>GET api/admin/tenants</c>. Lists the non-deleted tenants of the catalog with their active member
    /// counts, plus the host's tenant mode and first tenant id.
    /// </summary>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with <c>{tenantMode, firstTenantId, tenants[]}</c>; each tenant carries id, display
    /// name, status, <c>isFirst</c>, timestamps, <c>userCount</c> and the <c>tenantHash</c> pseudonym used in
    /// logs and spans.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenants = await _tenants.ListAsync(cancellationToken: cancellationToken);
        // One grouped count for the whole catalog instead of loading every membership of every tenant.
        var counts = await _memberships.CountByTenantsAsync(
            tenants.Select(tenant => tenant.Id).ToArray(),
            cancellationToken: cancellationToken);
        return Ok(new
        {
            tenantMode = globalSettings.TenantMode.ToString(),
            firstTenantId = globalSettings.FirstTenantId,
            tenants = tenants.Select(tenant => ToResponse(tenant, counts.GetValueOrDefault(tenant.Id)))
        });
    }

    /// <summary>One tenant of the catalog, with its member count. Deleted tenants are reported as not found.</summary>
    [HttpGet("{tenantId}")]
    public async Task<IActionResult> Get(
        string tenantId,
        CancellationToken cancellationToken)
    {
        var tenant = await _tenants.GetAsync(NormalizeTenant(tenantId), cancellationToken);
        if (tenant is null || tenant.Status == TenantStatus.Deleted)
        {
            return NotFound();
        }

        return Ok(ToResponse(
            tenant,
            await _memberships.CountByTenantAsync(tenant.Id, cancellationToken: cancellationToken)));
    }

    /// <summary>
    /// <c>PUT api/admin/tenants/mode</c>. Switches the host between single-tenant and multi-tenant mode and
    /// audits the change.
    /// </summary>
    /// <param name="request">Body with <c>TenantMode</c>, <c>SingleTenant</c> or <c>MultiTenant</c>
    /// (case-insensitive).</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with the new mode name as a string; <c>400</c> for an unknown mode; <c>409</c> when
    /// the first tenant does not exist yet or the settings store refuses the update (<see
    /// cref="InvalidOperationException"/>).</returns>
    [HttpPut("mode")]
    public async Task<IActionResult> UpdateMode(
        [FromBody] UpdateTenantModeRequest request,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<TenantMode>(
                request.TenantMode,
                ignoreCase: true,
                out var tenantMode))
        {
            return BadRequest(new { message = "Tenant mode must be SingleTenant or MultiTenant." });
        }

        var current = await _globalSettings.GetAsync(cancellationToken);
        var firstTenant = await _tenants.GetAsync(
            current.FirstTenantId,
            cancellationToken);
        if (firstTenant is null || firstTenant.Status == TenantStatus.Deleted)
        {
            return Conflict(new { message = "Create the first tenant before changing tenant mode." });
        }

        try
        {
            await _globalSettings.UpsertAsync(
                current with
                {
                    TenantMode = tenantMode,
                    UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
                },
                current.Version,
                cancellationToken);
            await AuditAsync(
                current.FirstTenantId,
                SecurityAuditAction.TenantModeChanged,
                $"Changed tenant mode to '{tenantMode}'.",
                cancellationToken);
            return Ok((await _globalSettings.GetAsync(cancellationToken)).TenantMode.ToString());
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/tenants</c>. Creates an active tenant. The first tenant ever created becomes the
    /// platform tenant and is recorded in the global settings. The creating user keeps their built-in profiles
    /// and host-level grants in the new tenant. While the host is single-tenant, a non-first tenant is created
    /// but the answer reports <c>signInAvailable: false</c> with an explanatory note.
    /// </summary>
    /// <param name="request">Body with the tenant id (normalized to trimmed lower case) and display name.</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>201</c> with the tenant summary; <c>400</c> when the id is blank or the store rejects the
    /// values; <c>409</c> when the first tenant is already configured or the id exists.</returns>
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateTenantRequest request,
        CancellationToken cancellationToken)
    {
        var tenantId = NormalizeTenant(request.TenantId);
        if (tenantId == "default" && string.IsNullOrWhiteSpace(request.TenantId))
        {
            return BadRequest(new { message = "Tenant id is required." });
        }

        var current = await _globalSettings.GetAsync(cancellationToken);
        var existing = await _tenants.ListAsync(
            includeDeleted: true,
            cancellationToken: cancellationToken);
        var isFirst = existing.All(tenant => !tenant.IsFirst);
        if (!isFirst && existing.Count == 0)
        {
            return Conflict(new { message = "The tenant catalog is inconsistent." });
        }

        if (isFirst && current.Version > 0)
        {
            return Conflict(new { message = "The first tenant is already configured." });
        }

        if (!isFirst
            && current.Version > 0
            && current.FirstTenantId.Equals(
                tenantId,
                StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { message = "The first tenant already exists." });
        }

        var now = DateTimeOffset.UtcNow;
        try
        {
            var tenant = await _tenants.CreateAsync(
                new Tenant(
                    tenantId,
                    request.DisplayName,
                    TenantStatus.Active,
                    isFirst,
                    now,
                    now),
                cancellationToken);

            if (isFirst && current.Version == 0)
            {
                await _globalSettings.UpsertAsync(
                    current with
                    {
                        FirstTenantId = tenant.Id,
                        UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
                    },
                    current.Version,
                    cancellationToken);
            }

            await ProvisionCreatorAccessAsync(
                tenant,
                cancellationToken);
            await AuditAsync(
                tenant.Id,
                SecurityAuditAction.TenantCreated,
                "Created tenant.",
                cancellationToken);

            // Creating a tenant while the host is single-tenant is intended (create the tenants, then switch the mode), but nobody
            // can sign in to it until the mode is MultiTenant: say so in the answer instead of leaving it to the first sign-in.
            var signInAvailable = tenant.IsFirst
                || (await _globalSettings.GetAsync(cancellationToken)).TenantMode == TenantMode.MultiTenant;
            return CreatedAtAction(nameof(List), new
            {
                tenant.Id,
                tenant.DisplayName,
                status = tenant.Status.ToString(),
                tenant.IsFirst,
                tenant.CreatedAt,
                tenant.UpdatedAt,
                userCount = await _memberships.CountByTenantAsync(tenant.Id, cancellationToken: cancellationToken),
                signInAvailable,
                note = signInAvailable
                    ? null
                    : "The host is in single-tenant mode: only the first tenant accepts sign-in. Switch the tenant mode to MultiTenant (PUT /api/admin/tenants/mode) before users sign in to this tenant."
            });
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>PUT api/admin/tenants/{tenantId}</c>. Renames a tenant and/or changes its status between active and
    /// suspended; blank fields are left unchanged. A status change invalidates cached access for the tenant and a
    /// suspension is audited. The first tenant and the tenant of the caller cannot be suspended.
    /// </summary>
    /// <param name="tenantId">Tenant id from the route.</param>
    /// <param name="request">Body with optional <c>DisplayName</c> and <c>Status</c> (<c>Active</c> or
    /// <c>Suspended</c>).</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with the tenant; <c>404</c> when it does not exist or is deleted; <c>400</c> for an
    /// invalid status (including <c>Deleted</c>, which has its own endpoint); <c>409</c> when suspending the
    /// first tenant or the caller's own tenant.</returns>
    [HttpPut("{tenantId}")]
    public async Task<IActionResult> Update(
        string tenantId,
        [FromBody] UpdateTenantRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await _tenants.GetAsync(NormalizeTenant(tenantId), cancellationToken);
        if (existing is null || existing.Status == TenantStatus.Deleted)
        {
            return NotFound();
        }

        var status = existing.Status;
        if (!string.IsNullOrWhiteSpace(request.Status)
            && !Enum.TryParse(request.Status, ignoreCase: true, out status))
        {
            return BadRequest(new { message = "Tenant status must be Active or Suspended." });
        }

        if (status == TenantStatus.Deleted)
        {
            return BadRequest(new { message = "Use delete to remove a tenant." });
        }

        if (status != TenantStatus.Active)
        {
            // The first tenant hosts the platform administration: suspending it would lock everybody out. The stores refuse it too.
            if (existing.IsFirst)
            {
                return Conflict(new { message = "The first tenant cannot be suspended or deleted." });
            }

            if (string.Equals(
                    User.FindFirstValue(LariClaimTypes.TenantId),
                    existing.Id,
                    StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(new { message = "You cannot suspend the tenant you are signed in to. Switch to another tenant first." });
            }
        }

        try
        {
            var updated = await _tenants.UpdateAsync(
                existing with
                {
                    DisplayName = string.IsNullOrWhiteSpace(request.DisplayName)
                        ? existing.DisplayName
                        : request.DisplayName.Trim(),
                    Status = status,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                cancellationToken);
            if (existing.Status != updated.Status)
            {
                await _access.InvalidateAsync(updated.Id, AccessInvalidationReasons.Tenant, CancellationToken.None);
            }

            if (existing.Status != updated.Status
                && updated.Status == TenantStatus.Suspended)
            {
                await AuditAsync(
                    updated.Id,
                    SecurityAuditAction.TenantSuspended,
                    "Suspended tenant.",
                    cancellationToken);
            }
            return Ok(ToResponse(
                updated,
                await _memberships.CountByTenantAsync(updated.Id, cancellationToken: cancellationToken)));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>DELETE api/admin/tenants/{tenantId}</c>. Soft-deletes a tenant, revokes and removes the OAuth tokens of
    /// its MCP servers when that service is wired, invalidates cached access and audits the deletion.
    /// </summary>
    /// <param name="tenantId">Tenant id from the route.</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when the tenant does not exist; <c>409</c> when it is the
    /// caller's own (non-first) tenant or the store refuses (for example the first tenant).</returns>
    [HttpDelete("{tenantId}")]
    public async Task<IActionResult> Delete(
        string tenantId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.Equals(
                    User.FindFirstValue(LariClaimTypes.TenantId),
                    NormalizeTenant(tenantId),
                    StringComparison.OrdinalIgnoreCase)
                && (await _tenants.GetAsync(NormalizeTenant(tenantId), cancellationToken)) is { IsFirst: false })
            {
                return Conflict(new { message = "You cannot delete the tenant you are signed in to. Switch to another tenant first." });
            }

            var deleted = await _tenants.SoftDeleteAsync(NormalizeTenant(tenantId), cancellationToken);
            if (!deleted)
            {
                return NotFound();
            }

            if (_mcpOAuth is not null)
            {
                // Revokes (best effort) and deletes the OAuth tokens of the tenant's MCP servers.
                await _mcpOAuth.CleanupTenantAsync(NormalizeTenant(tenantId), User.FindFirstValue(ClaimTypes.NameIdentifier), CancellationToken.None);
            }

            await _access.InvalidateAsync(NormalizeTenant(tenantId), AccessInvalidationReasons.Tenant, CancellationToken.None);
            await AuditAsync(
                NormalizeTenant(tenantId),
                SecurityAuditAction.TenantDeleted,
                "Soft-deleted tenant.",
                cancellationToken);
            return NoContent();
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }

    /// <summary>
    /// Lists the users in the administrator's current tenant and shows their
    /// access in the selected tenant. This gives a global tenant administrator
    /// a user directory from which access can be granted without requiring a
    /// context switch first.
    /// </summary>
    [HttpGet("{tenantId}/access")]
    public async Task<IActionResult> ListAccess(
        string tenantId,
        CancellationToken cancellationToken)
    {
        var target = await _tenants.GetAsync(NormalizeTenant(tenantId), cancellationToken);
        if (target is null || target.Status == TenantStatus.Deleted)
        {
            return NotFound();
        }

        var sourceTenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (string.IsNullOrWhiteSpace(sourceTenantId))
        {
            return Unauthorized();
        }

        var sourceUsers = await _users.ListProfilesAsync(sourceTenantId, cancellationToken);
        // Profile ids, names and the effective roles and permissions are those of the TARGET tenant's membership.
        var described = await _access.DescribeUsersAsync(target.Id, sourceUsers, cancellationToken);
        var result = new List<TenantUserAccessResponse>(sourceUsers.Count);
        for (var index = 0; index < sourceUsers.Count; index++)
        {
            var sourceUser = sourceUsers[index];
            var membership = await _memberships.GetAsync(
                sourceUser.UserId,
                target.Id,
                cancellationToken);
            var targetAccount = await _users.GetByIdAsync(
                target.Id,
                sourceUser.UserId,
                cancellationToken);
            result.Add(new TenantUserAccessResponse(
                sourceUser.UserId,
                sourceUser.Email,
                sourceUser.UserName,
                sourceUser.DisplayName,
                described[index].Roles,
                described[index].Permissions,
                membership is { IsActive: true } && targetAccount?.Profile.IsActive == true,
                membership is not null)
            {
                ProfileIds = described[index].ProfileIds,
                Profiles = described[index].Profiles
            });
        }

        return Ok(new
        {
            tenantId = target.Id,
            tenantDisplayName = target.DisplayName,
            users = result.OrderBy(user => user.DisplayName, StringComparer.OrdinalIgnoreCase)
        });
    }

    /// <summary>
    /// <c>PUT api/admin/tenants/{tenantId}/access/{userId}</c>. Sets a user's access in the target tenant: active
    /// flag, the access profiles assigned there and, optionally, the host-level permissions granted directly. The
    /// user must exist in the caller's own tenant; the caller must hold every host-level permission it adds.
    /// Changing one's own access in another tenant cannot lock the caller out of the tenant they administer from.
    /// Audited.
    /// </summary>
    /// <param name="tenantId">Tenant id from the route.</param>
    /// <param name="userId">User id from the route.</param>
    /// <param name="request">Body with required <c>IsActive</c> and <c>ProfileIds</c>, optional
    /// <c>Permissions</c> (host-level ids only) and optional <c>Version</c> for optimistic concurrency.</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with the user's resulting access; <c>400</c> (<c>required_field</c>,
    /// <c>use_access_profiles</c>, or profile assignment failures); <c>401</c> without a tenant claim; <c>403</c>
    /// (<c>grant_not_allowed</c> and assignment refusals); <c>404</c> for an unknown or deleted target tenant or
    /// a user missing from the caller's tenant; <c>409</c> (<c>version_conflict</c>) on a stale
    /// version.</returns>
    [HttpPut("{tenantId}/access/{userId}")]
    public async Task<IActionResult> UpdateAccess(
        string tenantId,
        string userId,
        [FromBody] UpdateTenantUserAccessRequest request,
        CancellationToken cancellationToken)
    {
        // Both members are required: an absent one is never "clear the profiles" or "active".
        if (request.IsActive is null || request.ProfileIds is null)
        {
            return AccessResponses.BadRequest(
                "required_field",
                "isActive and profileIds are both required to update the access of a user.",
                new { fields = new[] { request.IsActive is null ? "isActive" : null, request.ProfileIds is null ? "profileIds" : null }.OfType<string>() });
        }

        var targetTenantId = NormalizeTenant(tenantId);
        var target = await _tenants.GetAsync(targetTenantId, cancellationToken);
        if (target is null || target.Status == TenantStatus.Deleted)
        {
            return NotFound();
        }

        var sourceTenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (string.IsNullOrWhiteSpace(sourceTenantId))
        {
            return Unauthorized();
        }

        var source = await _users.GetByIdAsync(sourceTenantId, userId, cancellationToken);
        if (source is null)
        {
            return NotFound();
        }

        var existing = await _users.GetByIdAsync(targetTenantId, userId, cancellationToken);
        var currentMembership = await _memberships.GetAsync(userId, targetTenantId, cancellationToken);
        var caller = AccessCaller.FromPrincipal(User);

        // Direct permissions on a membership are the host-level ones only; every tenant-level permission comes from a profile.
        var hostPermissions = request.Permissions is null
            ? null
            : NormalizeAccessValues(request.Permissions).Select(permission => permission.ToLowerInvariant()).ToArray();
        if (hostPermissions is not null)
        {
            var notHostLevel = hostPermissions.Where(permission => !LariPermissionCatalog.IsHostLevel(permission)).ToArray();
            if (notHostLevel.Length > 0)
            {
                return AccessResponses.BadRequest(
                    "use_access_profiles",
                    "Only host-level permissions can be granted directly; give tenant-level permissions through an access profile.",
                    new { permissions = notHostLevel });
            }

            // Only what is added is a grant: the caller must hold each host-level permission they hand on.
            var added = hostPermissions.Except(currentMembership?.Permissions ?? [], StringComparer.OrdinalIgnoreCase);
            if (AccessGrantRules.FirstRefusedHostPermission(caller, added) is { } refusedHost)
            {
                await _access.RefuseAsync(caller, targetTenantId, userId, new { userId, permission = refusedHost }, cancellationToken);
                return AccessResponses.ToActionResult(new AccessFailure(
                    StatusCodes.Status403Forbidden,
                    "grant_not_allowed",
                    $"You cannot grant the permission '{refusedHost}' because you do not hold it.",
                    new { permission = refusedHost }));
            }
        }

        var requested = request.ProfileIds
            .Select(AccessProfileRules.NormalizeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // The ids resolve in the TARGET tenant (a custom id of another tenant is unknown there).
        var assignmentFailure = await _access.ValidateAssignmentAsync(
            caller,
            targetTenantId,
            currentMembership?.ProfileIds ?? [],
            requested,
            cancellationToken);
        if (assignmentFailure is not null)
        {
            return AccessResponses.ToActionResult(assignmentFailure);
        }

        var account = (existing ?? source) with
        {
            Profile = (existing?.Profile ?? source.Profile) with { TenantId = targetTenantId }
        };
        var change = await _access.ApplyUserAccessChangeAsync(
            new UserAccessChange(
                caller,
                targetTenantId,
                account,
                request.IsActive.Value,
                requested,
                hostPermissions,
                // Editing oneself in ANOTHER tenant cannot lock the caller out of the tenant they administer from.
                SelfProtected: string.Equals(caller.TenantId, targetTenantId, StringComparison.OrdinalIgnoreCase),
                ExpectedVersion: request.Version),
            cancellationToken);
        if (!change.Succeeded)
        {
            return AccessResponses.ToActionResult(change.Failure!);
        }

        // A deactivated user's linked devices end for good: activating the user again does not bring them back.
        if (!request.IsActive.Value && HttpContext.RequestServices?.GetService<OAuthServerService>() is { } linking)
        {
            await linking.RevokeUserDevicesAsync(
                targetTenantId, change.Value!.Account.Profile.UserId, "The user was deactivated.", CancellationToken.None);
        }

        await AuditAsync(
            targetTenantId,
            SecurityAuditAction.TenantAccessChanged,
            $"Updated access for user '{userId}'.",
            cancellationToken);

        var described = await _access.DescribeUserAsync(targetTenantId, change.Value!.Account.Profile, cancellationToken);
        return Ok(new TenantUserAccessResponse(
            described.UserId,
            described.Email,
            described.UserName,
            described.DisplayName,
            described.Roles,
            described.Permissions,
            change.Value.Membership.IsActive && change.Value.Account.Profile.IsActive,
            HasAccess: true)
        {
            ProfileIds = described.ProfileIds,
            Profiles = described.Profiles
        });
    }

    private static object ToResponse(Tenant tenant, int userCount)
        => new
        {
            tenant.Id,
            tenant.DisplayName,
            status = tenant.Status.ToString(),
            tenant.IsFirst,
            tenant.CreatedAt,
            tenant.UpdatedAt,
            // Active members of the tenant (memberships with IsActive).
            userCount,
            // The pseudonym that logs and spans carry as tenant_hash, so an operator can filter Loki for this tenant.
            tenantHash = TenantHash.Compute(tenant.Id)
        };

    private async ValueTask ProvisionCreatorAccessAsync(
        Tenant tenant,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var currentTenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (userId is null || currentTenantId is null)
        {
            return;
        }

        var source = await _users.GetByIdAsync(
            currentTenantId,
            userId,
            cancellationToken);
        if (source is null)
        {
            return;
        }

        // The creator keeps the built-in profiles they hold (a custom profile id means nothing in the new tenant) and their host-level
        // grants, so the new tenant starts with the same administrators-by-profile as the tenant it was created from.
        var current = await _memberships.GetAsync(userId, currentTenantId, cancellationToken);
        var profileIds = (current?.ProfileIds ?? [])
            .Select(AccessProfileRules.NormalizeId)
            .Where(BuiltInAccessProfiles.IsBuiltInId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var hostPermissions = (current?.Permissions ?? []).Where(LariPermissionCatalog.IsHostLevel).ToArray();

        var now = DateTimeOffset.UtcNow;
        await _users.UpsertAsync(
            source with
            {
                Profile = source.Profile with
                {
                    TenantId = tenant.Id,
                    CreatedAt = now,
                    UpdatedAt = now,
                    IsActive = true,
                    Roles = [],
                    Permissions = [],
                    Profiles = []
                }
            },
            cancellationToken);
        await _memberships.UpsertAsync(
            new TenantMembership(
                userId,
                tenant.Id,
                [],
                hostPermissions,
                IsActive: true,
                now,
                now)
            {
                ProfileIds = profileIds
            },
            cancellationToken);
        await _access.InvalidateAsync(tenant.Id, AccessInvalidationReasons.Membership, cancellationToken);
    }

    private static string NormalizeTenant(string? tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? "default"
            : tenantId.Trim().ToLowerInvariant();

    private static IReadOnlyList<string> NormalizeAccessValues(IReadOnlyList<string>? values)
        => (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private async ValueTask AuditAsync(
        string tenantId,
        SecurityAuditAction action,
        string detail,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        // The change is already committed: the entry is retried and, if it still fails, logged and counted instead of turning it into a 500.
        await SecurityAuditWriter.RecordAfterCommitAsync(
            _audit,
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                tenantId,
                userId,
                // The identifier names what the event is about (the tenant), not the acting user, whose id is in UserId.
                string.IsNullOrWhiteSpace(tenantId) ? userId ?? "unknown" : tenantId,
                action,
                detail,
                DateTimeOffset.UtcNow),
            HttpContext?.RequestServices?.GetService<ILogger<TenantAdminController>>());
    }
}

/// <summary>Request body of <c>PUT api/admin/tenants/mode</c>.</summary>
/// <param name="TenantMode"><c>SingleTenant</c> or <c>MultiTenant</c>, case-insensitive; anything else is a
/// <c>400</c>.</param>
public sealed record UpdateTenantModeRequest(string TenantMode);

/// <summary>Request body of <c>POST api/admin/tenants</c>.</summary>
/// <param name="TenantId">Tenant id; trimmed and lower-cased. A blank value is rejected.</param>
/// <param name="DisplayName">Human-readable tenant name; validated by the tenant store.</param>
public sealed record CreateTenantRequest(string TenantId, string DisplayName);

/// <summary>Request body of <c>PUT api/admin/tenants/{tenantId}</c>.</summary>
/// <param name="DisplayName">New display name; <see langword="null"/> or blank keeps the current one.</param>
/// <param name="Status"><c>Active</c> or <c>Suspended</c> (case-insensitive); <see langword="null"/> or blank
/// keeps the current status.</param>
public sealed record UpdateTenantRequest(string? DisplayName = null, string? Status = null);

/// <summary>
/// The access of a user in a tenant, set by the host administrator: <c>profileIds</c> resolve in the target tenant and <c>permissions</c>
/// accepts only host-level ids (omitted keeps them). <c>isActive</c> and <c>profileIds</c> are required (<c>400 required_field</c> when
/// absent). <c>version</c> is optional: the version of the user's access in that tenant; when given and no longer current the change is
/// refused with <c>409 version_conflict</c>. Closed: <c>roles</c> in the body is a 400.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateTenantUserAccessRequest(
    IReadOnlyList<string>? ProfileIds = null,
    IReadOnlyList<string>? Permissions = null,
    bool? IsActive = null,
    long? Version = null);

/// <summary><c>Roles</c> and <c>Permissions</c> are the effective values in the tenant; <c>ProfileIds</c> and <c>Profiles</c> are what is assigned.</summary>
public sealed record TenantUserAccessResponse(
    string UserId,
    string Email,
    string UserName,
    string DisplayName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    bool IsActive,
    bool HasAccess)
{
    /// <summary>Ids of the access profiles assigned to the user in the tenant.</summary>
    public IReadOnlyList<string> ProfileIds { get; init; } = [];

    /// <summary>The assigned access profiles, as references (id and display data).</summary>
    public IReadOnlyList<AccessProfileReference> Profiles { get; init; } = [];
}
