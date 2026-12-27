using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Lari.AI.Runtime.Identity.Application;

/// <summary>
/// The administration of access profiles and of what users hold: validation of the text and the permissions, the escalation rules (a caller
/// grants only what they hold; a profile more powerful than the caller cannot be edited or deleted), optimistic concurrency, the delete guard,
/// clone, usage, the registration defaults, the last-administrator protection and the audit entries. It never reads a request: the web
/// controllers hand it an <see cref="AccessCaller"/> built from the claims and the parsed bodies.
/// </summary>
public sealed class AccessProfileService
{
    private const int UsagePageSize = 50;
    private const int RegistryCap = 1000;

    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    private readonly IConfiguration? _configuration;
    private readonly IAccessProfileStore _profiles;
    private readonly ITenantMembershipStore _memberships;
    private readonly IUserAccessStore _users;
    private readonly ISystemSettingsStore _settings;
    private readonly IPermissionCatalog _catalog;
    private readonly ISecurityAuditStore _audit;
    private readonly IAccessInvalidator _invalidator;
    private readonly IAgentRegistry? _agents;
    private readonly IAgentOverrideStore? _agentOverrides;
    private readonly IDistributedLockService? _locks;
    private readonly TimeProvider _clock;
    private readonly ILogger<AccessProfileService>? _logger;
    private readonly TimeSpan? _auditRetryDelay;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _adminGuards = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _erasures = new(StringComparer.Ordinal);
    private static readonly TimeSpan ErasureLockExpiry = TimeSpan.FromSeconds(60);

    /// <summary>Creates the service. Without the optional stores it uses in-memory ones.</summary>
    public AccessProfileService(
        IAccessProfileStore? profiles = null,
        ITenantMembershipStore? memberships = null,
        IUserAccessStore? users = null,
        ISystemSettingsStore? settings = null,
        IPermissionCatalog? catalog = null,
        ISecurityAuditStore? audit = null,
        IAccessInvalidator? invalidator = null,
        IAgentRegistry? agents = null,
        IAgentOverrideStore? agentOverrides = null,
        IDistributedLockService? locks = null,
        TimeProvider? clock = null,
        ILogger<AccessProfileService>? logger = null,
        TimeSpan? auditRetryDelay = null,
        IConfiguration? configuration = null)
    {
        _configuration = configuration;
        _profiles = profiles ?? new InMemoryAccessProfileStore();
        _memberships = memberships ?? new InMemoryTenantMembershipStore();
        _users = users ?? new InMemoryUserAccessStore();
        _settings = settings ?? new InMemorySystemSettingsStore();
        _catalog = catalog ?? new Authorization.PermissionCatalogService();
        _audit = audit ?? new InMemorySecurityAuditStore();
        _invalidator = invalidator ?? NoOpAccessInvalidator.Instance;
        _agents = agents;
        _agentOverrides = agentOverrides;
        _locks = locks;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _auditRetryDelay = auditRetryDelay;
    }

    // ------------------------------------------------------------------ profiles

    /// <summary>The built-in profiles followed by the tenant's custom profiles by name, each with its user count.</summary>
    public async ValueTask<IReadOnlyList<AccessProfileView>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var all = BuiltInAccessProfiles.All.Concat(await _profiles.ListAsync(tenant, cancellationToken)).ToArray();
        var views = new List<AccessProfileView>(all.Length);
        foreach (var profile in all)
        {
            views.Add(new AccessProfileView(
                profile.BuiltIn ? await WithContributedAsync(tenant, profile with { TenantId = tenant }, cancellationToken) : profile,
                await _memberships.CountByProfileAsync(tenant, profile.Id, cancellationToken: cancellationToken)));
        }

        return views;
    }

    // Administrators pass the checks of tools and modules too, so the profile as shown and as cloned lists those permissions. A
    // grant-restricted one is left out: the Administrator role alone does not hand it over.
    private async ValueTask<AccessProfile> WithContributedAsync(string tenant, AccessProfile profile, CancellationToken cancellationToken)
    {
        if (profile.Id != BuiltInAccessProfiles.AdministratorId)
        {
            return profile;
        }

        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        var contributed = catalog.Areas.SelectMany(area => area.Permissions)
            .Where(entry => entry.Source != PermissionSources.Platform && !entry.RestrictedGrant)
            .Select(entry => entry.Id);
        return profile with { Permissions = AccessProfileRules.NormalizePermissions([.. profile.Permissions, .. contributed]) };
    }

    /// <summary>
    /// Returns the profile with its user count. Fails with <c>profile_not_found</c> (404) when it does not exist.
    /// </summary>
    public async ValueTask<AccessResult<AccessProfileView>> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var profile = await FindAsync(tenant, id, cancellationToken);
        return profile is null
            ? AccessResult<AccessProfileView>.Fail(404, "profile_not_found", "The access profile does not exist.")
            : AccessResult<AccessProfileView>.Ok(new AccessProfileView(
                await WithContributedAsync(tenant, profile, cancellationToken),
                await _memberships.CountByProfileAsync(tenant, profile.Id, cancellationToken: cancellationToken)));
    }

    /// <summary>
    /// Creates a profile. Fails with <c>grant_not_allowed</c> (403) when the caller may not grant a permission, <c>profile_limit_reached</c> or <c>name_taken</c> (409), or the validation failure of the input.
    /// </summary>
    public async ValueTask<AccessResult<AccessProfile>> CreateAsync(AccessCaller caller, AccessProfileInput input, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(caller.TenantId);
        var validated = await ValidateInputAsync(tenant, input, currentPermissions: [], cancellationToken);
        if (validated.Failure is { } invalid)
        {
            return AccessResult<AccessProfile>.Fail(invalid);
        }

        var (name, description, permissions) = validated.Value;
        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        var refused = AccessGrantRules.FirstRefusal(caller, permissions, catalog);
        if (refused is not null)
        {
            await RefuseAsync(caller, tenant, "new", new { permission = refused.Permission, reason = refused.Reason }, cancellationToken);
            return AccessResult<AccessProfile>.Fail(403, "grant_not_allowed", refused.Message, new { permission = refused.Permission, reason = refused.Reason });
        }

        if (await _profiles.CountAsync(tenant, cancellationToken) >= AccessProfileLimits.MaxProfilesPerTenant)
        {
            return AccessResult<AccessProfile>.Fail(409, "profile_limit_reached", $"A tenant can have at most {AccessProfileLimits.MaxProfilesPerTenant} custom access profiles.");
        }

        var created = await CreateStoredAsync(tenant, caller.UserId, name, description, permissions, cancellationToken);
        if (!created.Succeeded)
        {
            return AccessResult<AccessProfile>.Fail(409, "name_taken", "An access profile with this name already exists.");
        }

        await AuditAsync(
            tenant,
            caller.UserId,
            created.Profile!.Id,
            SecurityAuditAction.AccessProfileCreated,
            new
            {
                name = created.Profile.Name,
                permissionCount = created.Profile.Permissions.Count,
                clonedFrom = (string?)null,
                restrictedGranted = permissions.Where(catalog.IsRestrictedGrant).ToArray()
            },
            cancellationToken);
        return AccessResult<AccessProfile>.Ok(created.Profile);
    }

    /// <summary>
    /// Updates a profile; the version the caller read is required. Fails with <c>builtin_read_only</c>, <c>version_conflict</c> or <c>name_taken</c> (409), <c>version_required</c> (400), <c>profile_not_found</c> (404), or <c>profile_more_powerful</c> or <c>grant_not_allowed</c> (403).
    /// </summary>
    public ValueTask<AccessResult<AccessProfile>> UpdateAsync(
        AccessCaller caller,
        string id,
        AccessProfileInput input,
        CancellationToken cancellationToken = default)
        => UnderAdministratorGuardAsync(
            Tenant(caller.TenantId),
            () => UpdateGuardedAsync(caller, id, input, cancellationToken),
            cancellationToken);

    private async ValueTask<AccessResult<AccessProfile>> UpdateGuardedAsync(
        AccessCaller caller,
        string id,
        AccessProfileInput input,
        CancellationToken cancellationToken)
    {
        var tenant = Tenant(caller.TenantId);
        if (BuiltInAccessProfiles.IsBuiltInId(id))
        {
            return AccessResult<AccessProfile>.Fail(409, "builtin_read_only", "Built-in access profiles cannot be edited. Clone the profile to make a custom one.");
        }

        var current = await _profiles.GetAsync(tenant, id, cancellationToken);
        if (current is null)
        {
            return AccessResult<AccessProfile>.Fail(404, "profile_not_found", "The access profile does not exist.");
        }

        if (input.Version is null)
        {
            return AccessResult<AccessProfile>.Fail(400, "version_required", "The version you read is required to update an access profile.");
        }

        var validated = await ValidateInputAsync(tenant, input, current.Permissions, cancellationToken);
        if (validated.Failure is { } invalid)
        {
            return AccessResult<AccessProfile>.Fail(invalid);
        }

        var (name, description, permissions) = validated.Value;
        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        var stronger = AccessGrantRules.FirstRefusal(caller, current.Permissions, catalog);
        if (stronger is not null)
        {
            await RefuseAsync(caller, tenant, current.Id, new { permission = stronger.Permission, reason = "profile_more_powerful", grantReason = stronger.Reason }, cancellationToken);
            return AccessResult<AccessProfile>.Fail(403, "profile_more_powerful", "You cannot edit an access profile that grants permissions you do not hold.", new { permission = stronger.Permission, reason = stronger.Reason });
        }

        // A profile that is a registration default is handed to everyone who signs up: it cannot gain a governance permission.
        if (permissions.FirstOrDefault(LariPermissionCatalog.IsGovernance) is { } governance
            && IsDefault(await _settings.GetAsync(tenant, cancellationToken), current.Id))
        {
            return AccessResult<AccessProfile>.Fail(GovernanceDefaultFailure(current, governance));
        }

        var added = permissions.Except(current.Permissions, StringComparer.Ordinal).ToArray();
        var removed = current.Permissions.Except(permissions, StringComparer.Ordinal).ToArray();
        var refused = AccessGrantRules.FirstRefusal(caller, added, catalog);
        if (refused is not null)
        {
            await RefuseAsync(caller, tenant, current.Id, new { permission = refused.Permission, reason = refused.Reason }, cancellationToken);
            return AccessResult<AccessProfile>.Fail(403, "grant_not_allowed", refused.Message, new { permission = refused.Permission, reason = refused.Reason });
        }

        // A grant-restricted permission can be handed out only by a holder: removing it from the profile that carries its last active
        // holder would leave nobody who can grant it through the API.
        foreach (var lost in removed.Where(catalog.IsRestrictedGrant))
        {
            if (await LosesLastRestrictedHolderAsync(tenant, lost, current.Id, null, cancellationToken))
            {
                return AccessResult<AccessProfile>.Fail(
                    409,
                    "last_restricted_holder",
                    $"The permission '{lost}' is grant-restricted and this profile carries its last active holder: assign it to another user first.",
                    new { permission = lost });
            }
        }

        var candidate = current with
        {
            Name = name,
            NameKey = AccessProfileRules.NameKey(name),
            Description = description,
            Permissions = permissions,
            UpdatedAt = _clock.GetUtcNow(),
            UpdatedBy = caller.UserId
        };
        AccessProfileWriteResult result;
        await _invalidator.InvalidateTenantAsync(tenant, AccessInvalidationReasons.Profile, cancellationToken);
        try
        {
            result = await _profiles.ReplaceAsync(candidate, input.Version.Value, cancellationToken);
        }
        finally
        {
            await _invalidator.InvalidateAfterWriteAsync(tenant, AccessInvalidationReasons.Profile, CancellationToken.None);
        }

        switch (result.Status)
        {
            case AccessProfileWriteStatus.Replaced:
                await AuditAsync(
                    tenant,
                    caller.UserId,
                    current.Id,
                    SecurityAuditAction.AccessProfileUpdated,
                    new
                    {
                        name = new { from = current.Name, to = result.Profile!.Name },
                        added,
                        removed,
                        restrictedGranted = added.Where(catalog.IsRestrictedGrant).ToArray(),
                        version = result.Profile.Version
                    },
                    cancellationToken);
                return AccessResult<AccessProfile>.Ok(result.Profile);
            case AccessProfileWriteStatus.VersionConflict:
                return AccessResult<AccessProfile>.Fail(409, "version_conflict", "Someone else changed this access profile. Reload it and apply your change again.", new { current = result.Profile });
            case AccessProfileWriteStatus.NameTaken:
                return AccessResult<AccessProfile>.Fail(409, "name_taken", "An access profile with this name already exists.");
            default:
                return AccessResult<AccessProfile>.Fail(404, "profile_not_found", "The access profile does not exist.");
        }
    }

    /// <summary>
    /// Deletes a profile. Fails with <c>builtin_read_only</c> or <c>profile_in_use</c> (409; users, agents or the registration defaults still reference it), <c>profile_not_found</c> (404) or <c>profile_more_powerful</c> (403).
    /// </summary>
    public async ValueTask<AccessResult<bool>> DeleteAsync(AccessCaller caller, string id, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(caller.TenantId);
        if (BuiltInAccessProfiles.IsBuiltInId(id))
        {
            return AccessResult<bool>.Fail(409, "builtin_read_only", "Built-in access profiles cannot be deleted.");
        }

        var current = await _profiles.GetAsync(tenant, id, cancellationToken);
        if (current is null)
        {
            return AccessResult<bool>.Fail(404, "profile_not_found", "The access profile does not exist.");
        }

        var stronger = AccessGrantRules.FirstRefusal(caller, current.Permissions, await _catalog.GetAsync(tenant, cancellationToken));
        if (stronger is not null)
        {
            await RefuseAsync(caller, tenant, current.Id, new { permission = stronger.Permission, reason = "profile_more_powerful", grantReason = stronger.Reason }, cancellationToken);
            return AccessResult<bool>.Fail(403, "profile_more_powerful", "You cannot delete an access profile that grants permissions you do not hold.", new { permission = stronger.Permission, reason = stronger.Reason });
        }

        var usage = await CountUsageAsync(tenant, current.Id, cancellationToken);
        if (usage.Users > 0 || usage.Agents > 0 || usage.RegistrationDefault)
        {
            return AccessResult<bool>.Fail(
                409,
                "profile_in_use",
                "Remove the access profile from its users, agents and the registration defaults first.",
                new { users = usage.Users, agents = usage.Agents, registrationDefault = usage.RegistrationDefault });
        }

        await _invalidator.InvalidateTenantAsync(tenant, AccessInvalidationReasons.Profile, cancellationToken);
        bool deleted;
        try
        {
            deleted = await _profiles.DeleteAsync(tenant, current.Id, cancellationToken);
        }
        finally
        {
            await _invalidator.InvalidateAfterWriteAsync(tenant, AccessInvalidationReasons.Profile, CancellationToken.None);
        }

        if (!deleted)
        {
            return AccessResult<bool>.Fail(404, "profile_not_found", "The access profile does not exist.");
        }

        await AuditAsync(
            tenant,
            caller.UserId,
            current.Id,
            SecurityAuditAction.AccessProfileDeleted,
            new { name = current.Name, permissionCount = current.Permissions.Count },
            cancellationToken);
        return AccessResult<bool>.Ok(true);
    }

    /// <summary>
    /// Copies a profile under <paramref name="requestedName"/>, or a generated name when it is <c>null</c>. Permissions the caller may not grant are left out and listed in the result.
    /// </summary>
    public async ValueTask<AccessResult<AccessProfileCloneResult>> CloneAsync(
        AccessCaller caller,
        string id,
        string? requestedName,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(caller.TenantId);
        var source = await FindAsync(tenant, id, cancellationToken);
        if (source is null)
        {
            return AccessResult<AccessProfileCloneResult>.Fail(404, "profile_not_found", "The access profile does not exist.");
        }

        if (await _profiles.CountAsync(tenant, cancellationToken) >= AccessProfileLimits.MaxProfilesPerTenant)
        {
            return AccessResult<AccessProfileCloneResult>.Fail(409, "profile_limit_reached", $"A tenant can have at most {AccessProfileLimits.MaxProfilesPerTenant} custom access profiles.");
        }

        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        source = await WithContributedAsync(tenant, source, cancellationToken);
        var granted = source.Permissions.Where(permission => AccessGrantRules.MayGrantPermission(caller, permission, catalog)).ToArray();
        var dropped = source.Permissions.Except(granted, StringComparer.Ordinal).ToArray();
        AccessProfileWriteResult created;
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            if (!AccessProfileRules.TryNormalizeName(requestedName, out var explicitName, out _))
            {
                return AccessResult<AccessProfileCloneResult>.Fail(400, "invalid_name", "The name must be 2 to 60 characters without control characters.");
            }

            if (BuiltInAccessProfiles.IsReservedNameKey(AccessProfileRules.NameKey(explicitName)))
            {
                return AccessResult<AccessProfileCloneResult>.Fail(400, "reserved_name", "This name is reserved for a built-in access profile.");
            }

            created = await CreateStoredAsync(tenant, caller.UserId, explicitName, source.Description, granted, cancellationToken);
            if (!created.Succeeded)
            {
                return AccessResult<AccessProfileCloneResult>.Fail(409, "name_taken", "An access profile with this name already exists.");
            }
        }
        else
        {
            // default(AccessProfileWriteResult) reads as "Created", so the loop is driven by Profile, not by Succeeded.
            created = new AccessProfileWriteResult(AccessProfileWriteStatus.NameTaken, null);
            for (var attempt = 1; attempt <= 50 && !created.Succeeded; attempt++)
            {
                var baseName = $"Copy of {source.Name}";
                var suffix = attempt == 1 ? string.Empty : $" ({attempt})";
                var candidate = baseName.Length + suffix.Length > AccessProfileLimits.NameMaxLength
                    ? baseName[..(AccessProfileLimits.NameMaxLength - suffix.Length)].TrimEnd() + suffix
                    : baseName + suffix;
                if (!AccessProfileRules.TryNormalizeName(candidate, out var normalized, out _)
                    || BuiltInAccessProfiles.IsReservedNameKey(AccessProfileRules.NameKey(normalized)))
                {
                    continue;
                }

                created = await CreateStoredAsync(tenant, caller.UserId, normalized, source.Description, granted, cancellationToken);
            }

            if (!created.Succeeded)
            {
                return AccessResult<AccessProfileCloneResult>.Fail(409, "name_taken", "Could not find a free name for the copy. Give it a name.");
            }
        }

        await AuditAsync(
            tenant,
            caller.UserId,
            created.Profile!.Id,
            SecurityAuditAction.AccessProfileCreated,
            new { name = created.Profile.Name, permissionCount = created.Profile.Permissions.Count, clonedFrom = source.Id, restrictedGranted = granted.Where(catalog.IsRestrictedGrant).ToArray() },
            cancellationToken);
        return AccessResult<AccessProfileCloneResult>.Ok(new AccessProfileCloneResult(created.Profile, dropped));
    }

    /// <summary>
    /// Returns who and what references the profile. Fails with <c>profile_not_found</c> (404) when it does not exist.
    /// </summary>
    public async ValueTask<AccessResult<AccessProfileUsage>> UsageAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var profile = await FindAsync(tenant, id, cancellationToken);
        if (profile is null)
        {
            return AccessResult<AccessProfileUsage>.Fail(404, "profile_not_found", "The access profile does not exist.");
        }

        var holders = await _memberships.ListByProfileAsync(tenant, profile.Id, UsagePageSize, cancellationToken: cancellationToken);
        var users = new List<AccessProfileUsageUser>(holders.Count);
        foreach (var holder in holders)
        {
            var account = await _users.GetByIdAsync(tenant, holder.UserId, cancellationToken);
            users.Add(new AccessProfileUsageUser(
                holder.UserId,
                account?.Profile.DisplayName ?? string.Empty,
                account?.Profile.Email ?? string.Empty,
                holder.IsActive && account?.Profile.IsActive == true));
        }

        var userCount = await _memberships.CountByProfileAsync(tenant, profile.Id, cancellationToken: cancellationToken);
        var agents = await FindAgentsAsync(tenant, profile.Id, cancellationToken);
        var settings = await _settings.GetAsync(tenant, cancellationToken);
        return AccessResult<AccessProfileUsage>.Ok(new AccessProfileUsage(
            users,
            userCount,
            agents.Take(UsagePageSize).ToArray(),
            agents.Count,
            IsDefault(settings, profile.Id)));
    }

    // ------------------------------------------------------------------ bootstrap

    /// <summary>The name of the custom profile that carries the host-configured restricted permissions of the first administrator.</summary>
    public const string BootstrapProfileName = "Bootstrap restricted permissions";

    /// <summary>
    /// Checks the ids a host configures for the first administrator (<c>Authentication:BootstrapRestrictedPermissions</c>): a valid permission
    /// id, not in the <c>lari.</c> namespace and not host-level. The catalogue is not consulted: the module that declares the permission
    /// may not be enabled for the tenant yet when the first administrator is created. Returns null when the list is acceptable.
    /// </summary>
    public static AccessFailure? ValidateBootstrapPermissions(IReadOnlyList<string> permissions)
    {
        var normalized = AccessProfileRules.NormalizePermissions(permissions);
        if (normalized.Count > AccessProfileLimits.MaxPermissionsPerProfile)
        {
            return new AccessFailure(400, "too_many_permissions", $"A profile can have at most {AccessProfileLimits.MaxPermissionsPerProfile} permissions.");
        }

        foreach (var permission in normalized)
        {
            if (!AccessProfileRules.IsValidPermissionId(permission) || LariPermissionCatalog.IsPlatformNamespace(permission))
            {
                return new AccessFailure(400, "invalid_bootstrap_permission", $"The bootstrap permission '{permission}' must be a permission id of a tool or module (not a 'lari.' permission).");
            }
        }

        return null;
    }

    /// <summary>
    /// Creates (or finds, when an earlier attempt already created it) the custom profile that holds the host-configured restricted permissions
    /// of the first administrator of a tenant. Written by the system, audited as <c>AccessProfileCreated</c> with <c>bootstrap: true</c>.
    /// Call <see cref="ValidateBootstrapPermissions"/> first.
    /// </summary>
    public async ValueTask<AccessResult<AccessProfile>> EnsureBootstrapProfileAsync(
        string tenantId,
        IReadOnlyList<string> permissions,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var normalized = AccessProfileRules.NormalizePermissions(permissions);
        var created = await CreateStoredAsync(
            tenant,
            "system",
            BootstrapProfileName,
            "Permissions that only a holder can grant, given to the first administrator by the host configuration.",
            normalized,
            cancellationToken);
        if (!created.Succeeded)
        {
            var nameKey = AccessProfileRules.NameKey(BootstrapProfileName);
            var existing = (await _profiles.ListAsync(tenant, cancellationToken)).FirstOrDefault(profile => profile.NameKey == nameKey);
            return existing is null
                ? AccessResult<AccessProfile>.Fail(409, "name_taken", "An access profile with this name already exists.")
                : AccessResult<AccessProfile>.Ok(existing);
        }

        await AuditAsync(
            tenant,
            "system",
            created.Profile!.Id,
            SecurityAuditAction.AccessProfileCreated,
            new
            {
                name = created.Profile.Name,
                permissionCount = created.Profile.Permissions.Count,
                clonedFrom = (string?)null,
                bootstrap = true,
                restrictedGranted = created.Profile.Permissions
            },
            cancellationToken);
        return AccessResult<AccessProfile>.Ok(created.Profile);
    }

    // ------------------------------------------------------------------ assignment

    /// <summary>
    /// Checks a list of profile ids a caller wants a user to hold in <paramref name="tenantId"/>: at most 10, every id exists in that tenant
    /// (a custom id of another tenant never does), and every <b>added</b> profile has permissions the caller holds. Returns null when allowed.
    /// </summary>
    public async ValueTask<AccessFailure?> ValidateAssignmentAsync(
        AccessCaller caller,
        string tenantId,
        IReadOnlyList<string> currentProfileIds,
        IReadOnlyList<string> requestedProfileIds,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var requested = NormalizeIds(requestedProfileIds);
        if (requested.Count > AccessProfileLimits.MaxProfilesPerUser)
        {
            return new AccessFailure(400, "too_many_profiles", $"A user can hold at most {AccessProfileLimits.MaxProfilesPerUser} access profiles.");
        }

        var definitions = new Dictionary<string, AccessProfile>(StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (var id in requested)
        {
            var profile = await FindAsync(tenant, id, cancellationToken);
            if (profile is null)
            {
                unknown.Add(id);
            }
            else
            {
                definitions[id] = profile;
            }
        }

        if (unknown.Count > 0)
        {
            return new AccessFailure(400, "unknown_profile", "Some access profiles do not exist in this tenant.", new { profileIds = unknown });
        }

        var current = NormalizeIds(currentProfileIds);
        var added = requested.Except(current, StringComparer.Ordinal).ToArray();
        if (added.Length == 0)
        {
            return null;
        }

        // The catalogue of the target tenant: that is where a grant-restricted permission is declared for the profile's tenant.
        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        foreach (var id in added)
        {
            var refused = AccessGrantRules.FirstRefusal(caller, definitions[id].Permissions, catalog);
            if (refused is not null)
            {
                await RefuseAsync(caller, tenant, id, new { profileId = id, permission = refused.Permission, reason = refused.Reason }, cancellationToken);
                return new AccessFailure(
                    403,
                    "grant_not_allowed",
                    refused.AssignMessage(definitions[id].Name),
                    new { profileId = id, permission = refused.Permission, reason = refused.Reason });
            }
        }

        return null;
    }

    /// <summary>
    /// Checks the registration defaults a caller saves: every id exists, none is <c>administrator</c>, none grants a governance permission
    /// (<see cref="PermissionDefinition.Governance"/>), and every <b>added</b> profile is one the caller may assign. Returns null when allowed. An empty list means the default (<c>viewer</c>) and is not checked.
    /// </summary>
    public async ValueTask<AccessFailure?> ValidateRegistrationDefaultsAsync(
        AccessCaller caller,
        IReadOnlyList<string> currentDefaults,
        IReadOnlyList<string> requestedDefaults,
        CancellationToken cancellationToken = default)
    {
        var requested = NormalizeIds(requestedDefaults);
        if (requested.Contains(BuiltInAccessProfiles.AdministratorId, StringComparer.Ordinal))
        {
            return new AccessFailure(400, "administrator_not_allowed_as_default", "The Administrator profile cannot be a registration default: self-registration would hand out the tenant.");
        }

        var assignment = await ValidateAssignmentAsync(caller, caller.TenantId, currentDefaults, requested, cancellationToken);
        if (assignment is not null)
        {
            return assignment;
        }

        // Every default is checked, not only the added ones: a registration default must never carry a governance permission, because
        // self-registration would hand it to anyone who signs up.
        foreach (var id in requested)
        {
            var profile = await FindAsync(caller.TenantId, id, cancellationToken);
            var governance = profile?.Permissions.FirstOrDefault(LariPermissionCatalog.IsGovernance);
            if (governance is not null)
            {
                return GovernanceDefaultFailure(profile!, governance);
            }
        }

        return null;
    }

    private static AccessFailure GovernanceDefaultFailure(AccessProfile profile, string permission)
        => new(
            400,
            "governance_not_allowed_as_default",
            $"The access profile '{profile.Name}' grants the governance permission '{permission}', so it cannot be a registration default: self-registration would hand it to anyone who signs up.",
            new { profileId = profile.Id, permission });

    /// <summary>
    /// Whether the caller may issue a password reset token for the account: whoever holds the token can sign in as that user, so the
    /// caller must be able to grant everything the user holds (<c>profile_more_powerful</c>), and an account that also belongs to another
    /// tenant needs <c>lari.tenants.manage</c> (<c>user_in_other_tenants</c>). Null when allowed.
    /// </summary>
    public async ValueTask<AccessFailure?> ValidatePasswordResetAsync(
        AccessCaller caller,
        string tenantId,
        UserAccessAccount account,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(account);
        var tenant = Tenant(tenantId);
        var userId = account.Profile.UserId;
        if (string.Equals(caller.UserId, userId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var memberships = await _memberships.ListByUserAsync(userId, includeInactive: true, cancellationToken);
        if (!caller.Holds(LariPermissions.TenantsManage)
            && memberships.Any(membership => !string.Equals(membership.TenantId, tenant, StringComparison.OrdinalIgnoreCase)))
        {
            await RefuseAsync(caller, tenant, userId, new { userId, reason = "user_in_other_tenants" }, cancellationToken);
            return new AccessFailure(403, "user_in_other_tenants", "This account also belongs to other tenants: only someone who manages tenants can reset its password.");
        }

        var target = await DescribeUserAsync(tenant, account.Profile, cancellationToken);
        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        var stronger = AccessGrantRules.FirstRefusal(caller, target.Permissions.Where(permission => !LariPermissionCatalog.IsHostLevel(permission)).ToArray(), catalog)?.Permission
            ?? AccessGrantRules.FirstRefusedHostPermission(caller, target.Permissions.Where(LariPermissionCatalog.IsHostLevel));
        if (stronger is null)
        {
            return null;
        }

        await RefuseAsync(caller, tenant, userId, new { userId, permission = stronger, reason = "profile_more_powerful" }, cancellationToken);
        return new AccessFailure(403, "profile_more_powerful", $"You cannot reset the password of a user who holds the permission '{stronger}', which you do not hold.", new { permission = stronger });
    }

    /// <summary>
    /// Applies a change to a user's access under the tenant guard (one change at a time per tenant, across replicas when the host has a lock
    /// service): everything is read again inside the guard, so the checks and the write see the same state. It enforces the version the caller
    /// read (when given), the assignment rules for what is added, the self-protection rule, the rule that a caller cannot remove or deactivate
    /// a user whose access exceeds their own (every profile and host-level permission the user would lose must be one the caller holds), and
    /// the last-administrator protection; then it writes the membership and only the account's active flag (never the password hash, the MFA
    /// material or the external logins, which another request may be changing), invalidates and audits (<c>UserAccessChanged</c>).
    /// </summary>
    public async ValueTask<AccessResult<UserAccessChangeResult>> ApplyUserAccessChangeAsync(
        UserAccessChange change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var tenant = Tenant(change.TenantId);
        var userId = change.Account.Profile.UserId;
        var requested = NormalizeIds(change.ProfileIds);
        return await UnderAdministratorGuardAsync(tenant, WriteAsync, cancellationToken);

        async ValueTask<AccessResult<UserAccessChangeResult>> WriteAsync()
        {
            // An account whose data is being erased stays deactivated. The lock is how another replica's erasure is seen.
            IDistributedLockHandle? notErasing = null;
            if (change.IsActive)
            {
                var key = ErasureKey(tenant, userId);
                if (_erasures.ContainsKey(key)
                    || (_locks is not null && (notErasing = await _locks.AcquireLockAsync(key, TimeSpan.FromSeconds(30), cancellationToken)) is null))
                {
                    return AccessResult<UserAccessChangeResult>.Fail(ErasureInProgress());
                }
            }

            await using var erasureLock = notErasing;
            var existing = await _memberships.GetAsync(userId, tenant, cancellationToken);
            if (change.ExpectedVersion is { } expected && expected != UserAccessVersion.Of(existing))
            {
                return AccessResult<UserAccessChangeResult>.Fail(
                    409,
                    "version_conflict",
                    "Someone else changed this user's access. Reload the user and apply your change again.",
                    new { currentVersion = UserAccessVersion.Of(existing) });
            }

            var currentIds = NormalizeIds(existing?.ProfileIds ?? []);
            var wasAdministrator = currentIds.Contains(BuiltInAccessProfiles.AdministratorId, StringComparer.Ordinal);
            var willBeAdministrator = requested.Contains(BuiltInAccessProfiles.AdministratorId, StringComparer.Ordinal);
            var storedAccount = await _users.GetByIdAsync(tenant, userId, cancellationToken);
            var wasActive = existing?.IsActive ?? change.Account.Profile.IsActive;

            // What is added is a grant: the caller must hold it. Checked here against the state read under the guard.
            if (await ValidateAssignmentAsync(change.Caller, tenant, currentIds, requested, cancellationToken) is { } assignmentFailure)
            {
                return AccessResult<UserAccessChangeResult>.Fail(assignmentFailure);
            }

            if (change.SelfProtected
                && string.Equals(change.Caller.UserId, userId, StringComparison.OrdinalIgnoreCase)
                && (!change.IsActive || (wasAdministrator && !willBeAdministrator)))
            {
                return AccessResult<UserAccessChangeResult>.Fail(400, "cannot_change_own_access", "You cannot deactivate yourself or remove your own Administrator profile.");
            }

            // What is taken away must not exceed the caller either: deactivating takes away everything the user holds, removing a profile
            // takes away that profile. A caller cannot lock out or downgrade someone more powerful than themselves.
            var deactivating = wasActive && !change.IsActive;
            var removedIds = currentIds.Except(requested, StringComparer.Ordinal).ToArray();
            var accessCatalog = await _catalog.GetAsync(tenant, cancellationToken);
            foreach (var id in deactivating ? currentIds : removedIds)
            {
                var profile = await FindAsync(tenant, id, cancellationToken);
                var stronger = profile is null ? null : AccessGrantRules.FirstRefusal(change.Caller, profile.Permissions, accessCatalog)?.Permission;
                if (stronger is not null)
                {
                    await RefuseAsync(change.Caller, tenant, userId, new { userId, profileId = id, permission = stronger, reason = "profile_more_powerful" }, cancellationToken);
                    return AccessResult<UserAccessChangeResult>.Fail(
                        403,
                        "profile_more_powerful",
                        $"You cannot {(deactivating ? "deactivate" : "change")} a user who holds the access profile '{profile!.Name}', which grants the permission '{stronger}' that you do not hold.",
                        new { profileId = id, permission = stronger });
                }
            }

            if (deactivating && existing is not null
                && AccessGrantRules.FirstRefusedHostPermission(change.Caller, existing.Permissions.Where(LariPermissionCatalog.IsHostLevel)) is { } hostStronger)
            {
                await RefuseAsync(change.Caller, tenant, userId, new { userId, permission = hostStronger, reason = "profile_more_powerful" }, cancellationToken);
                return AccessResult<UserAccessChangeResult>.Fail(
                    403,
                    "profile_more_powerful",
                    $"You cannot deactivate a user who holds the permission '{hostStronger}', which you do not hold.",
                    new { permission = hostStronger });
            }

            var losesAdministrator = wasAdministrator && wasActive && (!change.IsActive || !willBeAdministrator);
            if (losesAdministrator && !await AnotherActiveAdministratorExistsAsync(tenant, userId, cancellationToken))
            {
                return AccessResult<UserAccessChangeResult>.Fail(409, "last_administrator", "A tenant must keep at least one active administrator.");
            }

            if (wasActive && await FirstRestrictedPermissionLostAsync(tenant, userId, currentIds, change.IsActive ? requested : [], accessCatalog, cancellationToken) is { } lastHeld)
            {
                return AccessResult<UserAccessChangeResult>.Fail(
                    409,
                    "last_restricted_holder",
                    $"The permission '{lastHeld}' is grant-restricted and this user is its last active holder: assign it to another user first.",
                    new { permission = lastHeld });
            }

            var hostPermissions = change.HostPermissions is null
                ? (existing?.Permissions ?? []).Where(LariPermissionCatalog.IsHostLevel).ToArray()
                : change.HostPermissions.Where(LariPermissionCatalog.IsHostLevel).ToArray();
            var now = _clock.GetUtcNow();
            if (existing is not null && now.ToUnixTimeMilliseconds() <= UserAccessVersion.Of(existing))
            {
                // The version is the membership's update time in milliseconds: two changes in the same millisecond must not share one.
                now = DateTimeOffset.FromUnixTimeMilliseconds(UserAccessVersion.Of(existing) + 1);
            }

            TenantMembership membership;
            await _invalidator.InvalidateTenantAsync(tenant, AccessInvalidationReasons.Membership, cancellationToken);
            try
            {
                if (storedAccount is null)
                {
                    // A user the tenant did not hold yet (the host administrator grants access to another tenant): the account row is new, so
                    // there is nothing a concurrent change could lose. The persisted copy is not authoritative: effective values are filled in
                    // by the resolver when the API returns the user.
                    await _users.UpsertAsync(
                        change.Account with
                        {
                            Profile = change.Account.Profile with
                            {
                                TenantId = tenant,
                                IsActive = change.IsActive,
                                UpdatedAt = now,
                                Roles = [],
                                Permissions = [],
                                Profiles = []
                            }
                        },
                        cancellationToken);
                }
                else if (storedAccount.Profile.IsActive != change.IsActive)
                {
                    // Only the active flag: a rewrite of the whole account would overwrite a password hash, MFA secret or external login
                    // another request changed after this one read the account.
                    await _users.SetActiveAsync(tenant, userId, change.IsActive, now, cancellationToken);
                }

                membership = await _memberships.UpsertAsync(
                    new TenantMembership(userId, tenant, [], hostPermissions, change.IsActive, existing?.CreatedAt ?? change.Account.Profile.CreatedAt, now)
                    {
                        ProfileIds = requested
                    },
                    cancellationToken);
            }
            finally
            {
                await _invalidator.InvalidateAfterWriteAsync(tenant, AccessInvalidationReasons.Membership, CancellationToken.None);
            }

            var account = await _users.GetByIdAsync(tenant, userId, cancellationToken)
                ?? change.Account with { Profile = change.Account.Profile with { TenantId = tenant, IsActive = change.IsActive, UpdatedAt = now } };
            var added = requested.Except(currentIds, StringComparer.Ordinal).ToArray();
            var removed = currentIds.Except(requested, StringComparer.Ordinal).ToArray();
            await AuditAsync(
                tenant,
                change.Caller.UserId,
                userId,
                SecurityAuditAction.UserAccessChanged,
                new { isActive = new { from = wasActive, to = change.IsActive }, added, removed },
                cancellationToken);
            return AccessResult<UserAccessChangeResult>.Ok(new UserAccessChangeResult(account, membership, wasActive, added, removed));
        }
    }

    /// <summary>
    /// Whether <see cref="DeleteUserAsync"/> would accept the user now; writes nothing but the entry of a refused grant. A host that
    /// erases the user's data first asks this, so that nothing is erased for a deletion that would be refused.
    /// </summary>
    public async ValueTask<AccessFailure?> ValidateUserDeletionAsync(
        AccessCaller caller,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
        => (await CheckUserDeletionAsync(caller, Tenant(tenantId), userId, cancellationToken)).Failure;

    /// <summary>
    /// Deletes a deactivated user from the tenant, under the same guard as an access change: the account and the membership are removed, the
    /// security audit is kept and gets a <c>UserDeleted</c> entry with ids only. Refused for the caller's own account, an active account, a
    /// service account, a user whose access exceeds the caller's and the last administrator. The caller revokes sessions and tokens.
    /// </summary>
    public async ValueTask<AccessResult<bool>> DeleteUserAsync(
        AccessCaller caller,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        return await UnderAdministratorGuardAsync(tenant, DeleteGuardedAsync, cancellationToken);

        async ValueTask<AccessResult<bool>> DeleteGuardedAsync()
        {
            var check = await CheckUserDeletionAsync(caller, tenant, userId, cancellationToken);
            if (!check.Succeeded)
            {
                return AccessResult<bool>.Fail(check.Failure!);
            }

            var (storedId, currentIds) = check.Value!;
            await _invalidator.InvalidateTenantAsync(tenant, AccessInvalidationReasons.Membership, cancellationToken);
            try
            {
                // The account first: a store that cannot delete throws here, before anything changed.
                await _users.DeleteAsync(tenant, storedId, cancellationToken);
                // Once the account is gone the rest happens even if the request is abandoned.
                await _memberships.DeleteAsync(storedId, tenant, CancellationToken.None);
            }
            finally
            {
                await _invalidator.InvalidateAfterWriteAsync(tenant, AccessInvalidationReasons.Membership, CancellationToken.None);
            }

            await AuditAsync(tenant, caller.UserId, storedId, SecurityAuditAction.UserDeleted, new { profileIds = currentIds }, CancellationToken.None);
            return AccessResult<bool>.Ok(true);
        }
    }

    /// <summary>
    /// Marks the data of a deactivated user as being erased until the returned handle is disposed: meanwhile
    /// <see cref="ApplyUserAccessChangeAsync"/> refuses to activate the account and a second erasure is refused
    /// (<c>409 user_erasure_in_progress</c>). The deletion checks are made under the same guard, so no activation can slip between them.
    /// </summary>
    public async ValueTask<AccessResult<IAsyncDisposable>> BeginUserErasureAsync(
        AccessCaller caller,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        return await UnderAdministratorGuardAsync(tenant, BeginAsync, cancellationToken);

        async ValueTask<AccessResult<IAsyncDisposable>> BeginAsync()
        {
            var check = await CheckUserDeletionAsync(caller, tenant, userId, cancellationToken);
            if (!check.Succeeded)
            {
                return AccessResult<IAsyncDisposable>.Fail(check.Failure!);
            }

            var key = ErasureKey(tenant, check.Value!.UserId);
            if (!_erasures.TryAdd(key, 0))
            {
                return AccessResult<IAsyncDisposable>.Fail(ErasureInProgress());
            }

            IDistributedLockHandle? handle = null;
            try
            {
                if (_locks is not null)
                {
                    handle = await _locks.AcquireLockAsync(key, ErasureLockExpiry, cancellationToken);
                    if (handle is null)
                    {
                        _erasures.TryRemove(key, out _);
                        return AccessResult<IAsyncDisposable>.Fail(ErasureInProgress());
                    }
                }
            }
            catch
            {
                _erasures.TryRemove(key, out _);
                throw;
            }

            return AccessResult<IAsyncDisposable>.Ok(new UserErasure(this, key, handle));
        }
    }

    private static string ErasureKey(string tenant, string userId) => $"acp-user-erasure:{tenant}:{userId.ToLowerInvariant()}";

    private static AccessFailure ErasureInProgress()
        => new(409, "user_erasure_in_progress", "The data of this user is being erased. Wait for it to finish.");

    private sealed class UserErasure : IAsyncDisposable
    {
        private readonly AccessProfileService _service;
        private readonly string _key;
        private readonly IDistributedLockHandle? _handle;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _renewal;

        public UserErasure(AccessProfileService service, string key, IDistributedLockHandle? handle)
        {
            _service = service;
            _key = key;
            _handle = handle;
            _renewal = handle is null ? Task.CompletedTask : RenewAsync(handle);
        }

        // An erasure can outlast the lock's expiry, so the lock is renewed while it runs.
        private async Task RenewAsync(IDistributedLockHandle handle)
        {
            try
            {
                using var timer = new PeriodicTimer(ErasureLockExpiry / 3);
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    if (!await handle.RenewAsync(_stop.Token))
                    {
                        _service._logger?.LogWarning("The lock of a user data erasure was lost before the erasure finished.");
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _service._logger?.LogWarning(exception, "The lock of a user data erasure could not be renewed.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _renewal;
            _stop.Dispose();
            try
            {
                if (_handle is not null)
                {
                    await _handle.DisposeAsync();
                }
            }
            finally
            {
                _service._erasures.TryRemove(_key, out _);
            }
        }
    }

    /// <summary>Writes the <c>UserDataErased</c> entry of an erasure asked for together with a deletion: counts only, never content.</summary>
    public ValueTask RecordUserDataErasedAsync(AccessCaller caller, string tenantId, string userId, object counts, CancellationToken cancellationToken = default)
        => AuditAsync(Tenant(tenantId), caller.UserId, userId, SecurityAuditAction.UserDataErased, counts, cancellationToken);

    private sealed record DeletableUser(string UserId, IReadOnlyList<string> ProfileIds);

    private async ValueTask<AccessResult<DeletableUser>> CheckUserDeletionAsync(
        AccessCaller caller,
        string tenant,
        string userId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (string.Equals(caller.UserId, userId, StringComparison.OrdinalIgnoreCase))
        {
            return AccessResult<DeletableUser>.Fail(400, "cannot_delete_self", "You cannot delete your own account.");
        }

        var account = await _users.GetByIdAsync(tenant, userId, cancellationToken);
        if (account is null)
        {
            return AccessResult<DeletableUser>.Fail(404, "user_not_found", "The user does not exist.");
        }

        var storedId = account.Profile.UserId;
        if (ServiceAccounts.Read(_configuration).Contains(storedId))
        {
            return AccessResult<DeletableUser>.Fail(409, "service_account", "A service account is defined by the host and cannot be deleted.");
        }

        var membership = await _memberships.GetAsync(storedId, tenant, cancellationToken);
        if (account.Profile.IsActive && membership?.IsActive != false)
        {
            return AccessResult<DeletableUser>.Fail(409, "user_active", "Deactivate the user before deleting it.");
        }

        var currentIds = NormalizeIds(membership?.ProfileIds ?? []);
        var accessCatalog = await _catalog.GetAsync(tenant, cancellationToken);
        foreach (var id in currentIds)
        {
            var profile = await FindAsync(tenant, id, cancellationToken);
            var stronger = profile is null ? null : AccessGrantRules.FirstRefusal(caller, profile.Permissions, accessCatalog)?.Permission;
            if (stronger is not null)
            {
                await RefuseAsync(caller, tenant, storedId, new { userId = storedId, profileId = id, permission = stronger, reason = "profile_more_powerful" }, cancellationToken);
                return AccessResult<DeletableUser>.Fail(403, "profile_more_powerful", $"You cannot delete a user who holds the permission '{stronger}', which you do not hold.", new { permission = stronger });
            }
        }

        if (membership is not null
            && AccessGrantRules.FirstRefusedHostPermission(caller, membership.Permissions.Where(LariPermissionCatalog.IsHostLevel)) is { } hostStronger)
        {
            await RefuseAsync(caller, tenant, storedId, new { userId = storedId, permission = hostStronger, reason = "profile_more_powerful" }, cancellationToken);
            return AccessResult<DeletableUser>.Fail(403, "profile_more_powerful", $"You cannot delete a user who holds the permission '{hostStronger}', which you do not hold.", new { permission = hostStronger });
        }

        if (currentIds.Contains(BuiltInAccessProfiles.AdministratorId, StringComparer.Ordinal)
            && !await AnotherActiveAdministratorExistsAsync(tenant, storedId, cancellationToken))
        {
            return AccessResult<DeletableUser>.Fail(409, "last_administrator", "A tenant must keep at least one active administrator.");
        }

        return AccessResult<DeletableUser>.Ok(new DeletableUser(storedId, currentIds));
    }

    /// <summary>Writes the audit entry of a refused grant (<c>AccessGrantRefused</c>); ids only, never an e-mail.</summary>
    public ValueTask RefuseAsync(AccessCaller caller, string tenantId, string identifier, object detail, CancellationToken cancellationToken = default)
        => AuditAsync(Tenant(tenantId), caller.UserId, identifier, SecurityAuditAction.AccessGrantRefused, detail, cancellationToken);

    /// <summary>Tells the cache layer (when there is one) that the tenant's access changed. The default does nothing.</summary>
    public ValueTask InvalidateAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
        => _invalidator.InvalidateTenantAsync(Tenant(tenantId), reason, cancellationToken);

    /// <summary>The profile (built-in or custom) with this id in the tenant, or null.</summary>
    public async ValueTask<AccessProfile?> FindAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        var builtIn = BuiltInAccessProfiles.Find(id);
        if (builtIn is not null)
        {
            return builtIn with { TenantId = Tenant(tenantId) };
        }

        return string.IsNullOrWhiteSpace(id) ? null : await _profiles.GetAsync(Tenant(tenantId), id, cancellationToken);
    }

    /// <summary>
    /// The users as the API shows them: each account with the profile ids and names, the effective roles and the effective permissions of its
    /// membership in <paramref name="tenantId"/>. Unlike the resolver, an inactive user is described too (an administrator needs to see them);
    /// <c>IsActive</c> is the account's and the membership's flags together.
    /// </summary>
    public async ValueTask<IReadOnlyList<UserAccessProfile>> DescribeUsersAsync(
        string tenantId,
        IReadOnlyList<UserAccessProfile> accounts,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var custom = (await _profiles.ListAsync(tenant, cancellationToken)).ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        var serviceAccounts = ServiceAccounts.Read(_configuration);
        var described = new List<UserAccessProfile>(accounts.Count);
        foreach (var account in accounts)
        {
            var membership = await _memberships.GetAsync(account.UserId, tenant, cancellationToken);
            described.Add(Compose(account, membership, custom) with { IsServiceAccount = serviceAccounts.Contains(account.UserId) });
        }

        return described;
    }

    /// <summary>The single-user form of <see cref="DescribeUsersAsync"/>.</summary>
    public async ValueTask<UserAccessProfile> DescribeUserAsync(
        string tenantId,
        UserAccessProfile account,
        CancellationToken cancellationToken = default)
        => (await DescribeUsersAsync(tenantId, [account], cancellationToken))[0];

    private static UserAccessProfile Compose(
        UserAccessProfile account,
        TenantMembership? membership,
        IReadOnlyDictionary<string, AccessProfile> custom)
    {
        if (membership is null)
        {
            return account with { Roles = [], Permissions = [], Version = UserAccessVersion.Of(null) };
        }

        var references = new List<AccessProfileReference>();
        var permissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in NormalizeIds(membership.ProfileIds))
        {
            var profile = BuiltInAccessProfiles.Find(id) ?? (custom.TryGetValue(id, out var definition) ? definition : null);
            if (profile is null)
            {
                continue;
            }

            references.Add(new AccessProfileReference(profile.Id, profile.Name, profile.BuiltIn));
            permissions.UnionWith(profile.Permissions);
        }

        permissions.UnionWith(membership.Permissions.Where(LariPermissionCatalog.IsHostLevel));
        return account with
        {
            Roles = references.Where(reference => reference.BuiltIn).Select(reference => reference.Name).ToArray(),
            Permissions = permissions.Order(StringComparer.Ordinal).ToArray(),
            ProfileIds = references.Select(reference => reference.Id).ToArray(),
            Profiles = references,
            IsActive = account.IsActive && membership.IsActive,
            UpdatedAt = membership.UpdatedAt > account.UpdatedAt ? membership.UpdatedAt : account.UpdatedAt,
            Version = UserAccessVersion.Of(membership)
        };
    }

    // ------------------------------------------------------------------ internals

    private async ValueTask<AccessResult<(string Name, string Description, IReadOnlyList<string> Permissions)>> ValidateInputAsync(
        string tenant,
        AccessProfileInput input,
        IReadOnlyList<string> currentPermissions,
        CancellationToken cancellationToken)
    {
        if (!AccessProfileRules.TryNormalizeName(input.Name, out var name, out _))
        {
            return Failed(400, "invalid_name", $"The name must be {AccessProfileLimits.NameMinLength} to {AccessProfileLimits.NameMaxLength} characters without control characters.");
        }

        if (BuiltInAccessProfiles.IsReservedNameKey(AccessProfileRules.NameKey(name)))
        {
            return Failed(400, "reserved_name", "This name is reserved for a built-in access profile.");
        }

        if (!AccessProfileRules.TryNormalizeDescription(input.Description, out var description, out var descriptionError))
        {
            return Failed(400, descriptionError ?? "invalid_description", $"The description can have at most {AccessProfileLimits.DescriptionMaxLength} characters and {AccessProfileLimits.DescriptionMaxLines} lines.");
        }

        var permissions = AccessProfileRules.NormalizePermissions(input.Permissions);
        if (permissions.Count > AccessProfileLimits.MaxPermissionsPerProfile)
        {
            return Failed(400, "too_many_permissions", $"A profile can have at most {AccessProfileLimits.MaxPermissionsPerProfile} permissions.");
        }

        var catalog = await _catalog.GetAsync(tenant, cancellationToken);
        var kept = currentPermissions.ToHashSet(StringComparer.Ordinal);
        foreach (var permission in permissions)
        {
            if (LariPermissionCatalog.IsHostLevel(permission))
            {
                return Failed(400, "host_level_permission", $"The permission '{permission}' is host-level: it is granted to people, never to an access profile.");
            }

            if (!AccessProfileRules.IsValidPermissionId(permission)
                || (!catalog.ContainsTenantLevel(permission) && !kept.Contains(permission)))
            {
                return Failed(400, "unknown_permission", $"The permission '{permission}' is not in the permission catalogue.");
            }
        }

        return AccessResult<(string, string, IReadOnlyList<string>)>.Ok((name, description, permissions));

        static AccessResult<(string, string, IReadOnlyList<string>)> Failed(int status, string code, string message)
            => AccessResult<(string, string, IReadOnlyList<string>)>.Fail(status, code, message);
    }

    private async ValueTask<AccessProfileWriteResult> CreateStoredAsync(
        string tenant,
        string userId,
        string name,
        string description,
        IReadOnlyList<string> permissions,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        AccessProfileWriteResult result = default;
        await _invalidator.InvalidateTenantAsync(tenant, AccessInvalidationReasons.Profile, cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                result = await _profiles.CreateAsync(
                    new AccessProfile(
                        AccessProfileRules.NewCustomId(),
                        tenant,
                        name,
                        AccessProfileRules.NameKey(name),
                        description,
                        permissions,
                        BuiltIn: false,
                        Version: 1,
                        now,
                        userId,
                        now,
                        userId),
                    cancellationToken);
                if (result.Status != AccessProfileWriteStatus.IdTaken)
                {
                    break;
                }
            }
        }
        finally
        {
            await _invalidator.InvalidateAfterWriteAsync(tenant, AccessInvalidationReasons.Profile, CancellationToken.None);
        }

        return result;
    }

    private async ValueTask<(int Users, int Agents, bool RegistrationDefault)> CountUsageAsync(string tenant, string id, CancellationToken cancellationToken)
    {
        var users = await _memberships.CountByProfileAsync(tenant, id, cancellationToken: cancellationToken);
        var agents = (await FindAgentsAsync(tenant, id, cancellationToken)).Count;
        var settings = await _settings.GetAsync(tenant, cancellationToken);
        return (users, agents, IsDefault(settings, id));
    }

    private static bool IsDefault(Core.Identity.Configuration.LariSystemSettings settings, string id)
        => settings.DefaultProfileIds.Contains(id, StringComparer.OrdinalIgnoreCase);

    // Agents that list the profile in RequiredProfiles: the tenant's own agents and the host-defined ones visible to it, plus the host-defined
    // agents the tenant customized with an override of that field.
    private async ValueTask<IReadOnlyList<AccessProfileUsageAgent>> FindAgentsAsync(string tenant, string id, CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, AccessProfileUsageAgent>();
        IReadOnlyList<Core.Agents.Domain.AgentDefinition> agents = [];
        if (_agents is not null)
        {
            agents = await _agents.ListAsync(tenant, cancellationToken);
            foreach (var agent in agents.Take(RegistryCap))
            {
                if (agent.RequiredProfiles.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    found[agent.Id.Value] = new AccessProfileUsageAgent(agent.Id.Value, agent.Name);
                }
            }
        }

        if (_agentOverrides is not null)
        {
            foreach (var customization in await _agentOverrides.ListAsync(tenant, cancellationToken))
            {
                if (!customization.Fields.TryGetValue("requiredProfiles", out var json) || !OverrideListsProfile(json, id))
                {
                    continue;
                }

                var name = agents.FirstOrDefault(agent => agent.Id.Value == customization.AgentId)?.Name ?? customization.AgentId.ToString();
                found[customization.AgentId] = new AccessProfileUsageAgent(customization.AgentId, name);
            }
        }

        return found.Values.OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool OverrideListsProfile(string json, string id)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                && document.RootElement.EnumerateArray().Any(item =>
                    item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), id, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The first grant-restricted permission that the user holds through the current profiles, does not keep through the kept ones and
    // that no other active user holds; null when the change leaves every restricted permission with a holder.
    private async ValueTask<string?> FirstRestrictedPermissionLostAsync(
        string tenant,
        string userId,
        IReadOnlyList<string> currentIds,
        IReadOnlyList<string> keptIds,
        PermissionCatalogSnapshot catalog,
        CancellationToken cancellationToken)
    {
        var held = await RestrictedPermissionsOfAsync(tenant, currentIds, catalog, cancellationToken);
        if (held.Count == 0)
        {
            return null;
        }

        var kept = await RestrictedPermissionsOfAsync(tenant, keptIds, catalog, cancellationToken);
        foreach (var permission in held.Except(kept, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
        {
            if (await LosesLastRestrictedHolderAsync(tenant, permission, null, userId, cancellationToken))
            {
                return permission;
            }
        }

        return null;
    }

    private async ValueTask<HashSet<string>> RestrictedPermissionsOfAsync(
        string tenant,
        IReadOnlyList<string> profileIds,
        PermissionCatalogSnapshot catalog,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in profileIds)
        {
            var profile = await FindAsync(tenant, id, cancellationToken);
            foreach (var permission in profile?.Permissions.Where(catalog.IsRestrictedGrant) ?? [])
            {
                result.Add(permission);
            }
        }

        return result;
    }

    // True when the permission has at least one active holder today and no active holder would remain once the excluded profile (or the
    // excluded user) stops counting.
    private async ValueTask<bool> LosesLastRestrictedHolderAsync(
        string tenant,
        string permission,
        string? excludedProfileId,
        string? excludedUserId,
        CancellationToken cancellationToken)
    {
        var anyHolder = false;
        foreach (var profile in await _profiles.ListAsync(tenant, cancellationToken))
        {
            if (!profile.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var ofExcludedProfile = string.Equals(profile.Id, excludedProfileId, StringComparison.Ordinal);
            foreach (var holder in await _memberships.ListByProfileAsync(tenant, profile.Id, 1000, includeInactive: false, cancellationToken))
            {
                if ((await _users.GetByIdAsync(tenant, holder.UserId, cancellationToken))?.Profile.IsActive != true)
                {
                    continue;
                }

                anyHolder = true;
                if (!ofExcludedProfile && !string.Equals(holder.UserId, excludedUserId, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return anyHolder;
    }

    private async ValueTask<bool> AnotherActiveAdministratorExistsAsync(string tenant, string excludedUserId, CancellationToken cancellationToken)
    {
        var holders = await _memberships.ListByProfileAsync(tenant, BuiltInAccessProfiles.AdministratorId, 1000, includeInactive: false, cancellationToken);
        foreach (var holder in holders)
        {
            if (string.Equals(holder.UserId, excludedUserId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var account = await _users.GetByIdAsync(tenant, holder.UserId, cancellationToken);
            if (account?.Profile.IsActive == true)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="action"/> under a per-tenant guard: a semaphore in this process (the lock service of a single node does not
    /// exclude) and the host's <see cref="IDistributedLockService"/> across replicas. When a lock service exists and does not grant the lock,
    /// the operation fails closed (503) instead of running unguarded.
    /// </summary>
    public async ValueTask<AccessResult<T>> UnderAdministratorGuardAsync<T>(
        string tenantId,
        Func<ValueTask<AccessResult<T>>> action,
        CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        var gate = _adminGuards.GetOrAdd(tenant, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            IDistributedLockHandle? handle = null;
            if (_locks is not null)
            {
                try
                {
                    handle = await _locks.AcquireLockAsync($"acp-admin-guard:{tenant}", TimeSpan.FromSeconds(30), cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    handle = null;
                }

                if (handle is null)
                {
                    return AccessResult<T>.Fail(503, "admin_guard_unavailable", "The administrator check could not be made safely right now. Try again.");
                }
            }

            try
            {
                return await action();
            }
            finally
            {
                if (handle is not null)
                {
                    await handle.DisposeAsync();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // The entry of a change that is already committed (or of a refusal): a failing audit store must not turn it into a 500, so the write
    // is retried and, when it still fails, counted and logged at error level (see SecurityAuditWriter). The request's token is not used.
    private ValueTask AuditAsync(
        string tenant,
        string actorUserId,
        string identifier,
        SecurityAuditAction action,
        object detail,
        CancellationToken cancellationToken)
        => AuditCoreAsync(tenant, actorUserId, identifier, action, detail);

    private async ValueTask AuditCoreAsync(string tenant, string actorUserId, string identifier, SecurityAuditAction action, object detail)
        => await SecurityAuditWriter.RecordAfterCommitAsync(
            _audit,
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                tenant,
                string.IsNullOrWhiteSpace(actorUserId) ? null : actorUserId,
                identifier,
                action,
                JsonSerializer.Serialize(detail, AuditJson),
                _clock.GetUtcNow()),
            _logger,
            _auditRetryDelay);

    private static IReadOnlyList<string> NormalizeIds(IEnumerable<string> ids)
        => ids
            .Select(AccessProfileRules.NormalizeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string Tenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}

/// <summary>The invalidator of a host without a cache: nothing to invalidate, the next request reads the stores.</summary>
public sealed class NoOpAccessInvalidator : IAccessInvalidator
{
    /// <summary>The shared instance.</summary>
    public static readonly NoOpAccessInvalidator Instance = new();

    /// <inheritdoc />
    public ValueTask InvalidateTenantAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}
