using Lari.AI.Core.Runs.Ports;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Privacy;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Extensions.Web.Usage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Lari.AI.Extensions.Web.OAuthServer;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant administration API under <c>api/admin</c>: tenant settings, user access, agents, tools, budgets, memory policies, usage analytics and
/// the security audit. Every action is authorized by a permission policy named on the action. The controller carries
/// <see cref="RequireTenantClaimAttribute"/>, so a request whose principal has no tenant claim is answered with <c>401</c>; all data is read and
/// written for the tenant of the caller.
/// </summary>
[ApiController]
[RequireTenantClaim]
[Route("api/admin")]
public sealed class AdminController : ControllerBase
{
    private readonly ISystemSettingsStore _settings;
    private readonly IUserAccessStore _users;
    private readonly IAgentRegistry _agents;
    private readonly IToolRegistry _tools;
    private readonly IBudgetStore _budgets;
    private readonly IRagCatalogStore _ragCatalog;
    private readonly IIntegrationCatalogStore _integrations;
    private readonly IChatClientProvider _chatClients;
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IConfiguration _configuration;
    private readonly IMemoryPolicyStore _memoryPolicies;
    private readonly IMemoryAuditStore _memoryAudit;
    private readonly ISecurityAuditStore _securityAudit;
    private readonly IUsageAnalyticsService _usageAnalytics;
    private readonly IBudgetProgressService _budgetProgress;
    private readonly IModuleEnablementStore _moduleEnablement;
    private readonly IRagPolicyStore _ragPolicies;
    private readonly IMemoryPolicyTemplateStore _memoryPolicyTemplates;
    private readonly IMemoryRankingPolicyStore _memoryRankingPolicies;
    private readonly ITenantMembershipStore _memberships;
    private readonly ModuleAgentCustomizationService _moduleAgentCustomization;
    private readonly ISkillCatalog _skills;
    private readonly HookCommandAllowlist? _hookCommands;
    private readonly HookAuthoringOptions _hookAuthoring;
    private readonly AccessProfileService _access;
    private readonly IMemoryEmbeddingChangeGuard? _embeddingGuard;
    private readonly IReadOnlyList<IMemoryResultRanker> _memoryRankers;
    private readonly IMemoryGraphRecall? _memoryGraphRecall;

    /// <summary>Creates the controller; the services are resolved from dependency injection.</summary>
    /// <param name="settings">Stores the tenant system settings.</param>
    /// <param name="users">Stores user accounts and profiles.</param>
    /// <param name="agents">Reads agents; agent writes need it to be an <see cref="IMutableAgentRegistry"/> (otherwise <c>501</c>).</param>
    /// <param name="tools">Lists the tools an agent may be bound to.</param>
    /// <param name="budgets">Stores budgets.</param>
    /// <param name="ragCatalog">Lists the RAG collections an agent may use as knowledge bases.</param>
    /// <param name="integrations">Lists the API and MCP tools, to label tools by source.</param>
    /// <param name="chatClients">Resolves chat clients per provider module and lists the registered client names.</param>
    /// <param name="moduleRegistry">Lists the registered modules, to find model providers.</param>
    /// <param name="configuration">Host configuration: external sign-in credentials and host-pinned provider settings.</param>
    /// <param name="memoryPolicies">Stores the memory governance policy (tenant and per agent).</param>
    /// <param name="memoryAudit">Reads the memory audit trail.</param>
    /// <param name="securityAudit">Reads and writes the security audit trail.</param>
    /// <param name="usageAnalytics">Builds the usage report.</param>
    /// <param name="budgetProgress">Builds the budget progress report.</param>
    /// <param name="moduleEnablement">Tells which modules are enabled for the tenant.</param>
    /// <param name="ragPolicies">Resolves RAG policies an agent may be bound to.</param>
    /// <param name="memoryPolicyTemplates">Resolves memory policy templates an agent may be bound to.</param>
    /// <param name="memoryRankingPolicies">Stores the memory ranking policy (tenant and per agent).</param>
    /// <param name="skills">Lists the skills an agent may bind.</param>
    /// <param name="memberships">Tenant memberships; an in-memory store when <see langword="null"/>.</param>
    /// <param name="moduleAgentCustomization">Module agent defaults and reset logic; an instance without defaults when <see langword="null"/>.</param>
    /// <param name="hookCommands">Allow-list of command hooks; <see langword="null"/> means command hooks cannot be authored.</param>
    /// <param name="hookAuthoring">Per-tenant hook authoring options; <see cref="HookAuthoringOptions.Empty"/> when <see langword="null"/>.</param>
    /// <param name="access">Access profile service; built over <paramref name="memberships"/>, <paramref name="users"/>, <paramref name="settings"/> and <paramref name="securityAudit"/> when <see langword="null"/>.</param>
    /// <param name="embeddingGuard">Checks and describes tenant embedding changes; without it the memory policy answers no embedding view and no change is checked.</param>
    /// <param name="memoryRankers">The registered memory rankers; empty when <see langword="null"/>.</param>
    /// <param name="memoryGraphRecall">Graph recall service, used only to report whether graph recall is enabled.</param>
    public AdminController(
        ISystemSettingsStore settings,
        IUserAccessStore users,
        IAgentRegistry agents,
        IToolRegistry tools,
        IBudgetStore budgets,
        IRagCatalogStore ragCatalog,
        IIntegrationCatalogStore integrations,
        IChatClientProvider chatClients,
        IModuleRegistry moduleRegistry,
        IConfiguration configuration,
        IMemoryPolicyStore memoryPolicies,
        IMemoryAuditStore memoryAudit,
        ISecurityAuditStore securityAudit,
        IUsageAnalyticsService usageAnalytics,
        IBudgetProgressService budgetProgress,
        IModuleEnablementStore moduleEnablement,
        IRagPolicyStore ragPolicies,
        IMemoryPolicyTemplateStore memoryPolicyTemplates,
        IMemoryRankingPolicyStore memoryRankingPolicies,
        ISkillCatalog skills,
        ITenantMembershipStore? memberships = null,
        ModuleAgentCustomizationService? moduleAgentCustomization = null,
        HookCommandAllowlist? hookCommands = null,
        HookAuthoringOptions? hookAuthoring = null,
        AccessProfileService? access = null,
        IMemoryEmbeddingChangeGuard? embeddingGuard = null,
        IEnumerable<IMemoryResultRanker>? memoryRankers = null,
        IMemoryGraphRecall? memoryGraphRecall = null)
    {
        _embeddingGuard = embeddingGuard;
        _memoryRankers = memoryRankers?.ToArray() ?? [];
        _memoryGraphRecall = memoryGraphRecall;
        _hookCommands = hookCommands;
        _hookAuthoring = hookAuthoring ?? HookAuthoringOptions.Empty;
        _settings = settings;
        _users = users;
        _agents = agents;
        _tools = tools;
        _budgets = budgets;
        _ragCatalog = ragCatalog;
        _integrations = integrations;
        _chatClients = chatClients;
        _moduleRegistry = moduleRegistry;
        _configuration = configuration;
        _memoryPolicies = memoryPolicies;
        _memoryAudit = memoryAudit;
        _securityAudit = securityAudit;
        _usageAnalytics = usageAnalytics;
        _budgetProgress = budgetProgress;
        _moduleEnablement = moduleEnablement;
        _ragPolicies = ragPolicies;
        _memoryPolicyTemplates = memoryPolicyTemplates;
        _memoryRankingPolicies = memoryRankingPolicies;
        _skills = skills;
        _memberships = memberships ?? new InMemoryTenantMembershipStore();
        _moduleAgentCustomization = moduleAgentCustomization
            ?? new ModuleAgentCustomizationService([]);
        _access = access ?? new AccessProfileService(
            memberships: _memberships,
            users: _users,
            settings: _settings,
            audit: _securityAudit);
    }

    /// <summary>
    /// <c>GET api/admin/settings</c> (policy <c>lari.system.configure</c>). Returns <c>200</c> with the tenant settings: the registration and
    /// sign-in switches, <c>defaultProfileIds</c>, the default agent (<c>defaultAgentId</c>, <c>defaultAgentName</c>), <c>contextSettings</c>,
    /// <c>presentation</c>, <c>updatedAt</c> and whether Google and GitHub sign-in are configured on the host.
    /// </summary>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(TenantId, cancellationToken);
        return Ok(await ToSettingsResponseAsync(settings, cancellationToken));
    }

    /// <summary>
    /// <c>GET api/admin/context-settings</c> (policy <c>lari.system.configure</c>). Returns <c>200</c> with the default agent context settings of
    /// the tenant.
    /// </summary>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpGet("context-settings")]
    public async Task<IActionResult> GetContextSettings(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(TenantId, cancellationToken);
        return Ok(settings.DefaultAgentContext);
    }

    /// <summary>
    /// <c>PUT api/admin/context-settings</c> (policy <c>lari.system.configure</c>). Replaces the default agent context settings of the tenant with the
    /// request body, stamps the update time and user, and returns <c>200</c> with the stored settings. The body is not validated here.
    /// </summary>
    /// <param name="request">The new default agent context settings.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpPut("context-settings")]
    public async Task<IActionResult> UpdateContextSettings(
        [FromBody] DefaultAgentContextSettings request,
        CancellationToken cancellationToken)
    {
        var current = await _settings.GetAsync(TenantId, cancellationToken);
        var updated = current with
        {
            DefaultAgentContext = request,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
        };
        await _settings.UpsertAsync(updated, cancellationToken);
        return Ok(updated.DefaultAgentContext);
    }

    /// <summary>
    /// <c>GET api/admin/image-input-settings</c> (policy <c>lari.system.configure</c>). Returns <c>200</c> with how images attached to a chat
    /// message reach the agent for the tenant: straight to the chat model, described automatically by a vision model, or only through the
    /// <c>analyze_image</c> tool.
    /// </summary>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpGet("image-input-settings")]
    public async Task<IActionResult> GetImageInputSettings(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(TenantId, cancellationToken);
        return Ok(settings.ImageInput);
    }

    /// <summary>
    /// <c>PUT api/admin/image-input-settings</c> (policy <c>lari.system.configure</c>). Replaces the tenant's image input settings. Returns <c>200</c>
    /// with the stored settings, or <c>400</c> when the mode is unknown or a name is longer than 128 characters.
    /// </summary>
    /// <param name="request">The new image input settings.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpPut("image-input-settings")]
    public async Task<IActionResult> UpdateImageInputSettings(
        [FromBody] TenantImageInputSettings request,
        CancellationToken cancellationToken)
    {
        if (!request.TryValidate(out var error))
        {
            return BadRequest(new { error = "invalid_image_input_settings", message = error });
        }

        var normalized = request with
        {
            VisionClientName = string.IsNullOrWhiteSpace(request.VisionClientName) ? null : request.VisionClientName.Trim(),
            VisionModelId = string.IsNullOrWhiteSpace(request.VisionModelId) ? null : request.VisionModelId.Trim()
        };
        var current = await _settings.GetAsync(TenantId, cancellationToken);
        var updated = current with
        {
            ImageInput = normalized,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
        };
        await _settings.UpsertAsync(updated, cancellationToken);
        return Ok(updated.ImageInput);
    }

    /// <summary>
    /// <c>GET api/admin/presentation-settings</c> (policy <c>lari.system.configure</c>). Returns <c>200</c> with the tenant presentation settings
    /// (locale, currency, time zone).
    /// </summary>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpGet("presentation-settings")]
    public async Task<IActionResult> GetPresentationSettings(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(TenantId, cancellationToken);
        return Ok(TenantPresentationResponses.ToResponse(settings.Presentation));
    }

    /// <summary>
    /// <c>PUT api/admin/presentation-settings</c> (policy <c>lari.system.configure</c>). Replaces the tenant presentation settings (omitted fields
    /// fall back to the defaults) and returns <c>200</c> with the stored value. A locale, currency or time zone that
    /// <see cref="TenantPresentationSettings"/> rejects gives the invalid-presentation <c>400</c>.
    /// </summary>
    /// <param name="request">The locale, currency and time zone.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpPut("presentation-settings")]
    public async Task<IActionResult> UpdatePresentationSettings(
        [FromBody] UpdatePresentationSettingsRequest request,
        CancellationToken cancellationToken)
    {
        if (!TenantPresentationSettings.TryCreate(
                request.Locale,
                request.Currency,
                request.TimeZone,
                out var presentation,
                out var error))
        {
            return TenantPresentationResponses.InvalidPresentation(error);
        }

        var current = await _settings.GetAsync(TenantId, cancellationToken);
        var updated = current with
        {
            Presentation = presentation,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
        };
        await _settings.UpsertAsync(updated, cancellationToken);
        return Ok(TenantPresentationResponses.ToResponse(updated.Presentation));
    }

    /// <summary>
    /// <c>PUT api/admin/settings</c> (policy <c>lari.system.configure</c>). Replaces the tenant settings and returns <c>200</c> with the settings
    /// response. <c>presentation</c> and <c>contextSettings</c> keep the stored value when omitted; so does <c>defaultProfileIds</c> (an empty list
    /// becomes the built-in Viewer profile). Errors: <c>400</c> for an invalid presentation, for enabling Google or GitHub sign-in that is not
    /// configured on the host, or for a default agent that does not exist, is disabled or belongs to another tenant; <c>403 permission_required</c>
    /// when the default profiles or <c>selfRegistrationEnabled</c> change and the caller lacks <c>lari.profiles.manage</c>; the status of the access
    /// failure when the new registration defaults are not allowed for the caller. A changed default profile set also invalidates the tenant's access
    /// caches. The body type is closed: unknown members give <c>400</c>.
    /// </summary>
    /// <param name="request">The new tenant settings.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpPut("settings")]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] UpdateSystemSettingsRequest request,
        CancellationToken cancellationToken)
    {
        var currentSettings = await _settings.GetAsync(TenantId, cancellationToken);
        var presentation = currentSettings.Presentation;
        if (request.Presentation is { } requestedPresentation
            && !TenantPresentationSettings.TryCreate(
                requestedPresentation.Locale,
                requestedPresentation.Currency,
                requestedPresentation.TimeZone,
                out presentation,
                out var presentationError))
        {
            return TenantPresentationResponses.InvalidPresentation(presentationError);
        }

        if (request.GoogleAuthenticationEnabled
            && !LariExternalAuthentication.IsConfigured(_configuration, "Google"))
        {
            return BadRequest(new
            {
                message = "Configure Google ClientId and ClientSecret before enabling it."
            });
        }

        if (request.GitHubAuthenticationEnabled
            && !LariExternalAuthentication.IsConfigured(_configuration, "GitHub"))
        {
            return BadRequest(new
            {
                message = "Configure GitHub ClientId and ClientSecret before enabling it."
            });
        }

        if (request.DefaultAgentId.HasValue)
        {
            var selectedAgent = await _agents.GetAsync(new AgentId(request.DefaultAgentId.Value), TenantId, cancellationToken: cancellationToken);
            if (selectedAgent is null || !selectedAgent.IsEnabled
                || (!string.IsNullOrWhiteSpace(selectedAgent.TenantId)
                    && !selectedAgent.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase)))
            {
                return BadRequest(new { message = "The selected default agent does not exist or is disabled." });
            }
        }

        // Omitted keeps the stored defaults. Only a change is a grant: saving unrelated settings with the defaults unchanged is not,
        // so it neither needs lari.profiles.manage nor is checked again.
        var defaultProfileIds = request.DefaultProfileIds is null
            ? currentSettings.DefaultProfileIds
            : NormalizeProfileIds(request.DefaultProfileIds);
        if (defaultProfileIds.Count == 0)
        {
            defaultProfileIds = [BuiltInAccessProfiles.ViewerId];
        }

        // Who may sign up is part of the access model, not only a setting: switching self-registration on or off, like changing what a new
        // account receives, needs lari.profiles.manage in addition to lari.system.configure. Saving it unchanged does not.
        var defaultsChanged = !defaultProfileIds.ToHashSet(StringComparer.Ordinal).SetEquals(currentSettings.DefaultProfileIds);
        if ((defaultsChanged || request.SelfRegistrationEnabled != currentSettings.SelfRegistrationEnabled)
            && !LariAuthorization.Has(User, LariPermissions.ProfilesManage))
        {
            return AccessResponses.PermissionRequired(LariPermissions.ProfilesManage);
        }

        if (defaultsChanged)
        {
            var defaultsFailure = await _access.ValidateRegistrationDefaultsAsync(
                AccessCaller.FromPrincipal(User),
                currentSettings.DefaultProfileIds,
                defaultProfileIds,
                cancellationToken);
            if (defaultsFailure is not null)
            {
                return AccessResponses.ToActionResult(defaultsFailure);
            }
        }

        // A copy of the stored settings: what this route does not carry, such as the run limits, stays as it was.
        var settings = currentSettings with
        {
            TenantId = TenantId,
            SelfRegistrationEnabled = request.SelfRegistrationEnabled,
            PasswordRegistrationEnabled = request.PasswordRegistrationEnabled,
            GoogleAuthenticationEnabled = request.GoogleAuthenticationEnabled,
            GitHubAuthenticationEnabled = request.GitHubAuthenticationEnabled,
            DefaultAgentId = request.DefaultAgentId,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            DefaultAgentContext = request.ContextSettings ?? currentSettings.DefaultAgentContext,
            Presentation = presentation,
            DefaultProfileIds = defaultProfileIds
        };
        await _settings.UpsertAsync(settings, cancellationToken);
        if (defaultsChanged)
        {
            // The registration defaults decide what a new account holds, not what an existing one does, but every cache of the tenant's
            // access is told, so a change of the defaults is never the one thing a replica missed.
            await _access.InvalidateAsync(TenantId, AccessInvalidationReasons.Profile, CancellationToken.None);
        }

        return Ok(await ToSettingsResponseAsync(settings, cancellationToken));
    }

    /// <summary>
    /// <c>GET api/admin/users</c> (policy <c>lari.profiles.manage</c>). Returns <c>200</c> with the users of the tenant and the access profiles each
    /// holds, including the <c>version</c> to send back on update.
    /// </summary>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [HttpGet("users")]
    public async Task<IActionResult> ListUsers(CancellationToken cancellationToken)
        => Ok(await ListProfilesForTenantAsync(cancellationToken));

    /// <summary>
    /// <c>PUT api/admin/users/{userId}</c> (policy <c>lari.profiles.manage</c>). Sets the active flag and replaces the whole list of access profiles
    /// of a user, then returns <c>200</c> with the described user. Errors: <c>400 required_field</c> when <c>isActive</c> or <c>profileIds</c> is
    /// missing; <c>404</c> when the user is not in the tenant; any refusal of the access service for the assignment or the change (for example
    /// <c>403</c> for a grant the caller may not make, <c>409 version_conflict</c> when the given <c>version</c> is stale, <c>409 last_administrator</c>
    /// when the tenant would lose its last active administrator).
    /// </summary>
    /// <param name="userId">The id of the user in the tenant.</param>
    /// <param name="request">The active flag, the profile ids and the optional expected version.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [HttpPut("users/{userId}")]
    public async Task<IActionResult> UpdateUser(
        string userId,
        [FromBody] UpdateUserAccessRequest request,
        CancellationToken cancellationToken)
    {
        // Both members are required: an absent one is a client that does not know the closed shape, never "clear the profiles" or
        // "deactivate". A null in the body is absent as well.
        if (request.IsActive is null || request.ProfileIds is null)
        {
            return AccessResponses.BadRequest(
                "required_field",
                "isActive and profileIds are both required to update the access of a user.",
                new { fields = new[] { request.IsActive is null ? "isActive" : null, request.ProfileIds is null ? "profileIds" : null }.OfType<string>() });
        }

        var account = await _users.GetByIdAsync(TenantId, userId, cancellationToken);
        if (account is null)
        {
            return NotFound();
        }

        var caller = AccessCaller.FromPrincipal(User);
        var membership = await _memberships.GetAsync(account.Profile.UserId, TenantId, cancellationToken);
        var requested = NormalizeProfileIds(request.ProfileIds);
        var assignmentFailure = await _access.ValidateAssignmentAsync(
            caller,
            TenantId,
            membership?.ProfileIds ?? [],
            requested,
            cancellationToken);
        if (assignmentFailure is not null)
        {
            return AccessResponses.ToActionResult(assignmentFailure);
        }

        var change = await _access.ApplyUserAccessChangeAsync(
            new UserAccessChange(caller, TenantId, account, request.IsActive.Value, requested, ExpectedVersion: request.Version),
            cancellationToken);
        if (!change.Succeeded)
        {
            return AccessResponses.ToActionResult(change.Failure!);
        }

        // A deactivated user's linked devices end for good: activating the user again does not bring them back.
        if (!request.IsActive.Value && HttpContext.RequestServices?.GetService<OAuthServerService>() is { } linking)
        {
            await linking.RevokeUserDevicesAsync(
                TenantId, change.Value!.Account.Profile.UserId, "The user was deactivated.", CancellationToken.None);
        }

        return Ok(await _access.DescribeUserAsync(TenantId, change.Value!.Account.Profile, cancellationToken));
    }

    /// <summary>
    /// <c>DELETE api/admin/users/{userId}</c> (policy <c>lari.profiles.manage</c>). Deletes a deactivated user: the account, the membership,
    /// the sessions, the personal access tokens and the user's own MCP server sign-ins. The security audit is kept. Returns <c>204</c>. With <c>eraseData=true</c> the user's
    /// conversations, memories, media files and uploaded documents are erased first (<see cref="IDataSubjectEraser"/>) and it returns <c>200</c> with
    /// the counts; <c>409 erasure_incomplete</c> keeps the account so the request can be repeated, <c>501</c> when the host cannot erase. Errors: <c>400 cannot_delete_self</c>;
    /// <c>403</c> for a personal access token or <c>profile_more_powerful</c>; <c>404</c>; <c>409</c> <c>user_active</c>,
    /// <c>service_account</c>, <c>last_administrator</c> or <c>user_erasure_in_progress</c> (also answered to an activation meanwhile); <c>501</c> when the user store cannot delete.
    /// </summary>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [DenyPersonalToken]
    [HttpDelete("users/{userId}")]
    public async Task<IActionResult> DeleteUser(
        string userId,
        [FromServices] IAuthenticationSessionStore sessions,
        CancellationToken cancellationToken,
        [FromQuery] bool eraseData = false)
    {
        var caller = AccessCaller.FromPrincipal(User);
        // Read before the deletion: a store may match ids without case, and data, sessions and tokens are keyed by the stored one.
        var storedId = (await _users.GetByIdAsync(TenantId, userId, cancellationToken))?.Profile.UserId ?? userId;
        DataSubjectErasureResult? erased = null;
        if (eraseData)
        {
            // Nothing is erased for a deletion that would be refused.
            if (await _access.ValidateUserDeletionAsync(caller, TenantId, userId, cancellationToken) is { } refused)
            {
                return AccessResponses.ToActionResult(refused);
            }

            if (HttpContext.RequestServices.GetService<IDataSubjectEraser>() is not { } eraser)
            {
                return StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host cannot erase the data of a user." });
            }

            try
            {
                // An id no account has: a store that cannot delete says so here, before any data is erased.
                await _users.DeleteAsync(TenantId, Guid.NewGuid().ToString("N"), cancellationToken);
            }
            catch (NotSupportedException exception)
            {
                return StatusCode(StatusCodes.Status501NotImplemented, new { message = exception.Message });
            }

            var erasure = await _access.BeginUserErasureAsync(caller, TenantId, userId, cancellationToken);
            if (!erasure.Succeeded)
            {
                return AccessResponses.ToActionResult(erasure.Failure!);
            }

            // Released when the request ends, after the account is gone or kept: it cannot be reactivated meanwhile.
            HttpContext.Response.RegisterForDisposeAsync(erasure.Value!);

            // Not tied to the request: an abandoned one must not erase data and skip the audit entry below.
            erased = await eraser.EraseAsync(
                new DataSubjectErasureRequest(TenantId, storedId) { IncludeUploadedDocuments = true },
                CancellationToken.None);
            await _access.RecordUserDataErasedAsync(
                caller,
                TenantId,
                storedId,
                new
                {
                    memories = erased.MemoriesDeleted,
                    conversations = erased.ConversationsDeleted,
                    documents = erased.DocumentsDeleted,
                    mediaDeleted = erased.MediaDeleted,
                    failures = erased.Failures.Count
                },
                CancellationToken.None);
            if (!erased.Complete)
            {
                // The account stays: it is what the retry is made against.
                return Conflict(new
                {
                    message = "Part of the user's data could not be erased, so the account was kept. Try again.",
                    code = "erasure_incomplete",
                    failures = erased.Failures
                });
            }
        }

        AccessResult<bool> deleted;
        try
        {
            deleted = await _access.DeleteUserAsync(caller, TenantId, userId, cancellationToken);
        }
        catch (NotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = exception.Message });
        }

        if (!deleted.Succeeded)
        {
            return AccessResponses.ToActionResult(deleted.Failure!);
        }

        // The account is gone: what still acts as it is revoked even if the request is abandoned.
        await sessions.RevokeForUserTenantAsync(storedId, TenantId, CancellationToken.None);
        if (HttpContext.RequestServices.GetService<IPersonalAccessTokenStore>() is { } tokens)
        {
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
            foreach (var token in await tokens.ListAsync(TenantId, storedId, CancellationToken.None))
            {
                await tokens.RevokeAsync(TenantId, token.Id, actor, DateTimeOffset.UtcNow, CancellationToken.None);
            }
        }

        // Kept data does not include the user's own sign-ins to MCP servers: their tokens act as the user at a third party.
        // The erasure above already removed them.
        if (erased is null && HttpContext.RequestServices.GetService<McpOAuthFlowService>() is { } mcpSignIns)
        {
            try
            {
                await mcpSignIns.CleanupUserAsync(TenantId, storedId, CancellationToken.None);
            }
            catch (Exception exception)
            {
                // The account is already gone, so the deletion is not reported as failed.
                HttpContext.RequestServices.GetService<ILogger<AdminController>>()?.LogError(
                    exception, "The MCP server sign-ins of a deleted user could not be removed.");
            }
        }

        return erased is null
            ? NoContent()
            : Ok(new
            {
                memoriesDeleted = erased.MemoriesDeleted,
                conversationsDeleted = erased.ConversationsDeleted,
                documentsDeleted = erased.DocumentsDeleted,
                mediaDeleted = erased.MediaDeleted,
                notReached = erased.NotReached
            });
    }

    /// <summary>
    /// <c>POST api/admin/users/{userId}/password-reset</c> (policy <c>lari.profiles.manage</c>). Returns <c>200</c> with a single-use
    /// <c>token</c> and its <c>expiresAt</c> (24 hours); the administrator hands it to the user, who sets the new password with
    /// <c>POST api/auth/password/reset</c>. The administrator never sees or chooses a password. <c>404</c> when the user is not in the
    /// tenant; <c>403</c> for a personal access token; <c>409 no_local_password</c> for an inactive account or one without a local password; <c>403</c> <c>profile_more_powerful</c>
    /// or <c>user_in_other_tenants</c>.
    /// </summary>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [DenyPersonalToken]
    [HttpPost("users/{userId}/password-reset")]
    public async Task<IActionResult> IssuePasswordReset(
        string userId,
        [FromServices] ILariAuthenticationService authentication,
        CancellationToken cancellationToken)
    {
        var account = await _users.GetByIdAsync(TenantId, userId, cancellationToken);
        if (account is null)
        {
            return NotFound();
        }

        var caller = AccessCaller.FromPrincipal(User);
        if (await _access.ValidatePasswordResetAsync(caller, TenantId, account, cancellationToken) is { } refused)
        {
            return AccessResponses.ToActionResult(refused);
        }

        try
        {
            var ticket = await authentication.CreatePasswordResetAsync(
                TenantId, account.Profile.UserId, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown", TimeSpan.FromHours(24), cancellationToken);
            return ticket is null
                ? Conflict(new { message = "This account is inactive or has no local password.", code = "no_local_password" })
                : Ok(new
                {
                    token = ticket.Token,
                    expiresAt = ticket.ExpiresAt,
                    emailAvailable = !string.IsNullOrWhiteSpace(account.Profile.Email)
                        && HttpContext.RequestServices.GetService<IPasswordResetNotifier>() is not null
                });
        }
        catch (NotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/users/{userId}/password-reset/email</c> (policy <c>lari.profiles.manage</c>). Sends a new single-use password
    /// link to the account's own e-mail address; a link issued before stops working at once. Same refusals as
    /// <c>password-reset</c>, plus <c>409 mail_not_configured</c> and <c>502 mail_failed</c>. The answer never carries the token.
    /// </summary>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [DenyPersonalToken]
    [HttpPost("users/{userId}/password-reset/email")]
    public async Task<IActionResult> EmailPasswordReset(
        string userId,
        [FromServices] ILariAuthenticationService authentication,
        CancellationToken cancellationToken)
    {
        var account = await _users.GetByIdAsync(TenantId, userId, cancellationToken);
        if (account is null)
        {
            return NotFound();
        }

        var caller = AccessCaller.FromPrincipal(User);
        if (await _access.ValidatePasswordResetAsync(caller, TenantId, account, cancellationToken) is { } refused)
        {
            return AccessResponses.ToActionResult(refused);
        }

        if (HttpContext.RequestServices.GetService<IPasswordResetNotifier>() is not { } notifier || string.IsNullOrWhiteSpace(account.Profile.Email))
        {
            return Conflict(new { message = "E-mail is not configured. Copy the link instead.", code = "mail_not_configured" });
        }

        var ticket = await authentication.CreatePasswordResetAsync(
            TenantId, account.Profile.UserId, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown", TimeSpan.FromHours(24), cancellationToken);
        if (ticket is null)
        {
            return Conflict(new { message = "This account is inactive or has no local password.", code = "no_local_password" });
        }

        try
        {
            await notifier.SendAsync(
                new PasswordResetNotification(TenantId, account.Profile.UserId, account.Profile.Email, account.Profile.DisplayName, ticket.Token, ticket.ExpiresAt),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            // Only the type: a delivery error may quote the address or the token.
            HttpContext.RequestServices.GetService<ILogger<AdminController>>()?.LogError(
                "The password link for tenant {TenantId} could not be sent ({Error}).", TenantId, exception.GetType().Name);
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "The e-mail could not be sent. Copy the link instead.", code = "mail_failed" });
        }

        return Ok(new { sent = true, expiresAt = ticket.ExpiresAt });
    }

    /// <summary>
    /// <c>GET api/admin/agents</c> (policy <c>lari.agents.manage</c>). Returns <c>200</c> with the agents of the tenant ordered by name. Each entry
    /// carries the definition plus delegation topology (<c>parentAgentIds</c>, <c>childAgentIds</c>, first-level and delegation-only flags), whether
    /// it is shared, host-defined or customized, <c>customizedFields</c> and the <c>hostDefault</c> values of those fields.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agents")]
    public async Task<IActionResult> ListAgents(CancellationToken cancellationToken)
    {
        var agents = await _agents.ListAsync(TenantId, cancellationToken);
        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        var customizations = await LoadCustomizationsAsync(cancellationToken);
        return Ok(agents
            .OrderBy(agent => agent.Name)
            .Select(agent => ToAgentResponse(agent, defaults, agents, customizations)));
    }

    /// <summary>
    /// <c>GET api/admin/agents/usage</c> (policy <c>lari.agents.manage</c>). For each agent of the tenant: how many of its tools ask
    /// for approval, when it last ran and how many runs it had in the last 30 days. The two last values are absent (<c>null</c>) when the
    /// run store cannot tell; a null <c>lastRunAt</c> with a count of zero means no kept run.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agents/usage")]
    public async Task<IActionResult> ListAgentUsage(CancellationToken cancellationToken)
    {
        var agents = await _agents.ListAsync(TenantId, cancellationToken);
        var asking = (await _tools.ListAsync(ToolQuery.All, TenantId, cancellationToken))
            .Where(tool => tool.EffectiveRequiresApproval)
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runs = HttpContext.RequestServices.GetService<IRunStore>() is { } store
            ? await store.SummarizeAgentUsageAsync(TenantId, DateTimeOffset.UtcNow.AddDays(-30), cancellationToken)
            : null;
        return Ok(agents.Select(agent =>
        {
            var used = runs?.GetValueOrDefault(agent.Id.Value);
            return new
            {
                AgentId = agent.Id.Value,
                ToolsNeedingApproval = agent.Tools.Count(tool => asking.Contains(tool.Name)),
                Known = runs is not null,
                used?.LastRunAt,
                RunsLast30Days = used?.RunsSince ?? 0
            };
        }));
    }

    /// <summary>
    /// Lists the CLI execution profiles and provider connections this tenant may select.
    /// Credentials, executables and endpoints are never returned.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agent-execution-options")]
    public IActionResult ListAgentExecutionOptions()
    {
        var catalog = HttpContext.RequestServices.GetService<CliExecutionCatalog>();
        var profiles = catalog?.ListForTenant(TenantId) ?? [];
        return Ok(profiles.Select(profile => new
        {
            executionKind = profile.ExecutionKind,
            profileId = profile.Id,
            revision = profile.Revision,
            connections = profile.Connections.Where(connection => connection.IsEnabled).Select(connection => new
            {
                id = connection.Id,
                provider = connection.Provider,
                revision = connection.Revision,
                models = connection.Models.Select(model => new { id = model, name = model })
            })
        }));
    }

    /// <summary>
    /// The model-provider catalog. Without parameters it is the legacy native catalog (<c>name</c> and <c>models</c> per enabled
    /// provider module). With <paramref name="executionKind"/> it is the catalog of that execution type and the response carries
    /// <c>X-Lari-Catalog-Version: 2</c>: <c>lari</c> is the legacy array; <c>claude-code</c>, <c>codex</c> and <c>opencode</c>
    /// list the tenant's enabled CLI connections, optionally narrowed by <paramref name="executionProfileId"/>.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agent-providers")]
    public async Task<IActionResult> ListAgentProviders(
        [FromQuery] string? executionKind,
        [FromQuery] string? executionProfileId,
        CancellationToken cancellationToken)
    {
        var requestedKind = NormalizeOptional(executionKind)?.ToLowerInvariant();
        var requestedProfileId = NormalizeOptional(executionProfileId);
        if (Request.Query["executionKind"].Count > 1)
        {
            // A repeated parameter would otherwise bind its first value only; it is no valid execution type.
            Response.Headers["X-Lari-Catalog-Version"] = "2";
            return BadRequest(new { message = "Unknown agent execution type." });
        }

        if (requestedKind is null)
        {
            if (requestedProfileId is not null)
            {
                return BadRequest(new { message = "executionProfileId requires a CLI executionKind." });
            }

            return Ok(await ListModelProviderCatalogAsync(cancellationToken));
        }

        // Every response to a call that names an execution type carries the catalog version.
        Response.Headers["X-Lari-Catalog-Version"] = "2";
        if (requestedKind is not (AgentExecutionKinds.Lari or AgentExecutionKinds.ClaudeCode
            or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode))
        {
            return BadRequest(new { message = "Unknown agent execution type." });
        }

        if (requestedKind == AgentExecutionKinds.Lari)
        {
            if (requestedProfileId is not null)
            {
                return BadRequest(new { message = "executionProfileId requires a CLI executionKind." });
            }

            return Ok(await ListModelProviderCatalogAsync(cancellationToken));
        }

        // CLI kinds list the configured connections only: no provider module and no remote model listing is called.
        var catalog = HttpContext.RequestServices.GetService<CliExecutionCatalog>();
        var profiles = catalog?.ListForTenant(TenantId) ?? [];
        return Ok(profiles
            .Where(profile => string.Equals(profile.ExecutionKind, requestedKind, StringComparison.Ordinal)
                && (requestedProfileId is null || string.Equals(profile.Id, requestedProfileId, StringComparison.Ordinal)))
            .SelectMany(profile => profile.Connections
                .Where(connection => connection.IsEnabled)
                .Select(connection => new
                {
                    name = connection.Id,
                    connectionId = connection.Id,
                    executionKind = profile.ExecutionKind,
                    executionProfileId = profile.Id,
                    provider = connection.Provider,
                    revision = connection.Revision,
                    models = connection.Models.Select(model => new { id = model, name = model })
                })));
    }

    private async Task<List<object>> ListModelProviderCatalogAsync(CancellationToken cancellationToken)
    {
        var enablement = await _moduleEnablement.ListAsync(TenantId, cancellationToken);
        var enabledModules = enablement
            .Where(e => e.IsEnabled)
            .Select(e => e.ModuleName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var modelModules = _moduleRegistry.ListRegistered()
            .Where(m => m.Category == ModuleCategory.ModelProvider && !m.IsMediaOnly)
            .Where(m => enabledModules.Contains(m.Name))
            .ToArray();

        var results = new List<object>();
        foreach (var module in modelModules)
        {
            IReadOnlyList<LariModelInfo> models = [];
            string? configuredDefaultModel = null;
            object? listError = null;
            try
            {
                var client = await _chatClients.GetClientAsync(
                    module.Name, TenantId, cancellationToken);
                if (client is not null)
                {
                    configuredDefaultModel = (client.GetService(typeof(ChatClientMetadata))
                        as ChatClientMetadata)?.DefaultModelId;
                    if (client is ILariModelProvider modelProvider)
                    {
                        models = await modelProvider.ListModelsAsync(cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep the provider available when the remote model catalog is
                // temporarily unavailable. The configured default below still
                // gives the editor a selectable model. Only the error category
                // (and the provider request id when the adapter kept one) is
                // reported, never a provider message.
                listError = new
                {
                    category = (ex is LariException lariError ? lariError.Category : LariErrorCategory.InternalError).ToString(),
                    requestId = ex.Data["anthropic.request_id"] as string
                };
            }

            configuredDefaultModel ??= module.Parameters
                .FirstOrDefault(parameter => parameter.Name.Equals(
                    "Model", StringComparison.OrdinalIgnoreCase))?.DefaultValue;

            // A provider can be enabled while its remote catalog is
            // temporarily unavailable (or while credentials are being
            // configured). Keep the editor usable with the provider's
            // canonical declared default instead of falling back to a free
            // text field.
            if (string.IsNullOrWhiteSpace(configuredDefaultModel)
                && module.Name.Equals("openrouter", StringComparison.OrdinalIgnoreCase))
            {
                configuredDefaultModel = "google/gemini-3.5-flash-lite";
            }

            if (models.Count == 0)
            {
                // The live catalog cannot be read (no credentials yet, provider offline): offer the models the
                // provider's price list knows rather than only the configured default.
                models = await KnownProviderModels.ListChatModelsAsync(
                    HttpContext.RequestServices, module.Name, cancellationToken);
            }

            if (models.Count == 0 && !string.IsNullOrWhiteSpace(configuredDefaultModel))
            {
                models =
                [
                    new LariModelInfo(
                        configuredDefaultModel,
                        configuredDefaultModel,
                        "Configured default model",
                        SupportedParameters: [])
                ];
            }

            // List prices of the bundled catalog, for the editor to show beside each model; unknown ones stay null.
            var prices = HttpContext.RequestServices.GetService<Lari.AI.Core.Billing.Catalog.IPricingCatalog>();

            results.Add(new
            {
                name = module.DisplayName,
                error = listError,
                defaultModelId = configuredDefaultModel,
                models = models
                    .OrderBy(model => model.Name)
                    .Select(model => new
                    {
                        model.Id,
                        model.Name,
                        model.Description,
                        model.ContextLength,
                        inputPricePerMillion = prices?.GetModelPricing(module.Name, model.Id)?.PricePer1MInput,
                        outputPricePerMillion = prices?.GetModelPricing(module.Name, model.Id)?.PricePer1MOutput,
                        supportedParameters =
                            model.SupportedParameters ?? [],
                        lifecycle = model.Lifecycle,
                        deprecatedAt = model.DeprecatedAt,
                        retiresAt = model.RetiresAt,
                        capabilities = model.Capabilities
                    })
            });
        }

        return results;
    }

    /// <summary>
    /// <c>POST api/admin/agents</c> (policy <c>lari.agents.manage</c>). Creates a tenant agent with a new id and returns <c>201</c> with the agent
    /// response. <c>executionKind</c> defaults to the native <c>lari</c> loop. Errors: <c>501</c> when the agent store is read-only; <c>400</c> with
    /// <c>message</c> when validation fails (name and description required; a configured, enabled provider and a model for the native loop; a valid CLI
    /// selection for a CLI kind; temperature 0 to 2; <c>topP</c> above 0 up to 1; positive <c>topK</c> and <c>maxOutputTokens</c>; valid reasoning and
    /// delegation values; a valid response schema; provider settings the provider allows), or when a tool, knowledge base, delegation target, RAG
    /// or memory policy or skill does not exist in the tenant; <c>400</c> or <c>403</c> for invalid or not permitted hooks (command hooks need a
    /// tenant opt-in).
    /// </summary>
    /// <param name="request">The agent definition to create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpPost("agents")]
    public async Task<IActionResult> CreateAgent(
        [FromBody] SaveAgentRequest request,
        CancellationToken cancellationToken)
    {
        if (_agents is not IMutableAgentRegistry mutable)
        {
            return StatusCode(
                StatusCodes.Status501NotImplemented,
                new { message = "The agent store is read-only." });
        }

        if (SecretBindingGuard.RequiresSecretsPermission(request.SystemPrompt, existing: null) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return AccessResponses.PermissionRequired(LariPermissions.SecretsManage, "A prompt that reads a tenant secret also requires it, because the model receives the value and can repeat it.");
        }

        var executionKind = NormalizeExecutionKind(request.ExecutionKind, AgentExecutionKinds.Lari);
        var validation = await ValidateAgentAsync(request, executionKind, cancellationToken)
            ?? await ValidateAgentCeilingsAsync(request, executionKind, existing: null, cancellationToken);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }
        var isLari = executionKind == AgentExecutionKinds.Lari;

        var tools = await ResolveToolsAsync(request.ToolNames, cancellationToken);
        if (tools is null)
        {
            return BadRequest(new { message = "One or more tools do not exist." });
        }

        var knowledgeBases = await ResolveKnowledgeBasesAsync(
            request.KnowledgeBases,
            cancellationToken);
        if (knowledgeBases is null)
        {
            return BadRequest(new
            {
                message = "One or more collections do not exist or are disabled."
            });
        }

        var delegationTargets = await ResolveDelegationTargetsAsync(
            request.DelegationTargetNames,
            cancellationToken);
        if (delegationTargets is null)
        {
            return BadRequest(new
            {
                message = "One or more delegation agents do not exist in this tenant."
            });
        }

        var policies = await ResolvePolicyBindingsAsync(request, cancellationToken);
        if (policies is null)
        {
            return BadRequest(new
            {
                message = "One or more RAG/memory policies do not exist in this tenant."
            });
        }

        var skillBindings = await ResolveSkillBindingsAsync(request.SkillBindings, cancellationToken);
        if (skillBindings is null)
        {
            return BadRequest(new
            {
                message = "One or more selected skills do not exist in this tenant."
            });
        }

        var hooks = await ResolveHooksAsync(request.Hooks, cancellationToken);
        if (hooks.Error is not null)
        {
            return hooks.Error;
        }

        var providerOptions = await ResolveProviderOptionsAsync(request, isLari, cancellationToken);
        if (providerOptions.Error is not null)
        {
            return BadRequest(new { message = providerOptions.Error });
        }

        var fallbackModels = await ResolveFallbackModelsAsync(request, isLari, cancellationToken);
        if (fallbackModels.Error is not null)
        {
            return BadRequest(new { message = fallbackModels.Error });
        }

        if (await ValidateAuxiliaryModelsAsync(request, isLari, cancellationToken) is { } auxiliaryProblem)
        {
            return BadRequest(new { message = auxiliaryProblem });
        }

        var agent = new AgentDefinition
        {
            Hooks = hooks.Hooks ?? [],
            Id = AgentId.Create(),
            VersionId = AgentVersionId.Create(),
            TenantId = TenantId,
            Name = request.Name.Trim(),
            Description = request.Description.Trim(),
            SystemPrompt = request.SystemPrompt?.Trim() ?? string.Empty,
            ExecutionKind = executionKind,
            ExecutionProfileId = isLari ? null : request.ExecutionProfileId?.Trim(),
            ProviderConnectionId = isLari ? null : request.ProviderConnectionId?.Trim(),
            ChatClientName = isLari ? FindModelProvider(request.ChatClientName)!.Name : string.Empty,
            ModelId = request.ModelId?.Trim() ?? string.Empty,
            FallbackModels = fallbackModels.Models ?? [],
            Temperature = request.Temperature,
            TopP = request.TopP,
            TopK = request.TopK,
            MaxOutputTokens = request.MaxOutputTokens,
            MaxIterations = isLari ? request.MaxIterations : null,
            MaxToolCalls = isLari ? request.MaxToolCalls : null,
            MaxRunSeconds = request.MaxRunSeconds,
            MaxRunCostUsd = request.MaxRunCostUsd,
            MaxDelegationDepth = request.MaxDelegationDepth,
            MaxToolSeconds = request.MaxToolSeconds,
            ToolLimits = isLari ? request.ToolLimits : null,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier),
            ResponseSchema = request.ResponseSchema is null ? null : ToResponseSchema(request.ResponseSchema),
            IsEnabled = request.IsEnabled,
            DisabledChannels = Normalize(request.DisabledChannels, []).Select(channel => channel.ToLowerInvariant()).Distinct().ToArray(),
            ReplyLanguage = NormalizeOptional(request.ReplyLanguage),
            ReasoningEffort = isLari ? ParseOptionalEnum<ReasoningEffort>(request.ReasoningEffort) : null,
            ReasoningOutput = isLari ? ParseOptionalEnum<ReasoningOutput>(request.ReasoningOutput) : null,
            TimeContext = isLari ? ParseOptionalEnum<AgentTimeContext>(request.TimeContext) ?? AgentTimeContext.None : AgentTimeContext.None,
            AllowCodeExecution = isLari && request.AllowCodeExecution == true,
            TaskBudgetTokens = isLari ? request.TaskBudgetTokens : null,
            Outcome = isLari && request.Outcome is not null ? ToOutcome(request.Outcome) : null,
            AllowSelfDelegation = isLari && request.AllowSelfDelegation == true,
            SelfDelegationModels = isLari ? Normalize(request.SelfDelegationModels, []) : [],
            AllowDelegationContinuation = isLari && request.AllowDelegationContinuation == true,
            AllowProblemReports = isLari && request.AllowProblemReports == true,
            AllowPlans = isLari && request.AllowPlans == true,
            ToolExposureMode = isLari ? ParseOptionalEnum<ToolExposureMode>(request.ToolExposureMode) : null,
            ProviderOptions = providerOptions.Options,
            DelegationMode = ResolveDelegation(request, null).Mode,
            Tools = tools,
            SkillBindings = skillBindings,
            KnowledgeBases = knowledgeBases,
            DelegationTargets = delegationTargets,
            AutoDelegateToAllAgents = ResolveDelegation(request, null).AutoDelegate,
            RagPolicyId = policies.Value.RagPolicyId,
            MemoryPolicyId = policies.Value.MemoryPolicyId,
            Tags = Normalize(request.Tags, []),
            Risk = request.Risk ?? ToolRisk.ReadOnly,
            RequiresApproval = request.RequiresApproval ?? false,
            RequiredRoles = Normalize(request.RequiredRoles, []),
            RequiredProfiles = Normalize(request.RequiredProfiles, []),
            CreatedAt = DateTimeOffset.UtcNow
        };
        await mutable.RegisterAsync(agent, cancellationToken);
        await RecordAgentAuditAsync(SecurityAuditAction.AgentCreated, agent, "Agent created.", cancellationToken);
        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        return CreatedAtAction(nameof(ListAgents), ToAgentResponse(
            agent, defaults, [agent], AgentCustomizations.None, await AgentSaveWarningsAsync(agent, cancellationToken)));
    }

    /// <summary>
    /// <c>PUT api/admin/agents/{agentId}</c> (policy <c>lari.agents.manage</c>). Replaces the editable fields of an agent and returns <c>200</c> with
    /// the agent response. Members sent as <c>null</c> keep the stored hooks, response schema, reasoning options, provider settings, risk, approval
    /// flag, roles and profiles. For a host-defined agent the edit is stored as the tenant's field-level override and the host definition is never
    /// rewritten (its name, identity, kind and delegation mode stay the host's). Errors: <c>501</c> when the agent store is read-only; <c>404</c> when
    /// the agent does not exist or belongs to another tenant; <c>409</c> when the host cannot customize host-defined agents; <c>400</c> for the same
    /// validation failures as creation, or when the name of a host-defined agent changes (a delegation target may not be the agent itself).
    /// </summary>
    /// <param name="agentId">The id of the agent.</param>
    /// <param name="request">The new agent definition.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpPut("agents/{agentId:guid}")]
    public async Task<IActionResult> UpdateAgent(
        Guid agentId,
        [FromBody] SaveAgentRequest request,
        CancellationToken cancellationToken)
    {
        if (_agents is not IMutableAgentRegistry mutable)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var (existing, updated, refusal) = await BuildAgentUpdateAsync(agentId, request, cancellationToken);
        if (existing is null || updated is null)
        {
            return refusal!;
        }

        if (AgentOverlayRegistry.IsHostDefined(existing))
        {
            return await SaveHostAgentOverrideAsync(existing, updated, cancellationToken);
        }

        await mutable.RegisterAsync(updated, cancellationToken);
        var changed = ChangedAgentFields(existing, updated);

        if (changed.Count > 0)
        {
            await RecordAgentAuditAsync(
                SecurityAuditAction.AgentUpdated, updated, $"Changed fields: {string.Join(", ", changed)}.", cancellationToken);
        }

        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        var tenantAgents = (await _agents.ListAsync(TenantId, cancellationToken))
            .Select(agent => agent.Id == existing.Id ? updated : agent)
            .ToArray();
        return Ok(await ToAgentResponseAsync(
            updated, defaults, tenantAgents, cancellationToken, await AgentSaveWarningsAsync(updated, cancellationToken)));
    }

    /// <summary>
    /// <c>POST api/admin/agents/{agentId}/draft-test</c> (policies <c>lari.agents.manage</c> and <c>lari.runs.execute</c>). Validates the
    /// body as an update of the agent and keeps the result for testing, without saving it. Returns <c>200</c> with <c>versionId</c>, which
    /// <c>POST api/lari/runs</c> takes as <c>draftVersionId</c>. The draft keeps the saved agent's approval requirement and never raises its
    /// run cost limit. <c>501</c> when the host runs no drafts; otherwise the errors of the update.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpPost("agents/{agentId:guid}/draft-test")]
    public async Task<IActionResult> CreateDraftTest(
        Guid agentId,
        [FromBody] SaveAgentRequest request,
        CancellationToken cancellationToken)
    {
        if (!LariAuthorization.Has(User, LariPermissions.RunsExecute))
        {
            return AccessResponses.PermissionRequired(LariPermissions.RunsExecute, "Testing an agent runs it.");
        }

        if (_agents is not AgentOverlayRegistry { Drafts: { } drafts })
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host cannot test an unsaved agent." });
        }

        var (existing, updated, refusal) = await BuildAgentUpdateAsync(agentId, request, cancellationToken);
        if (existing is null || updated is null)
        {
            return refusal!;
        }

        var draft = updated with
        {
            VersionId = AgentDraftVersions.Create(),
            RequiresApproval = existing.RequiresApproval || updated.RequiresApproval,
            MaxRunCostUsd = existing.MaxRunCostUsd is { } cap && (updated.MaxRunCostUsd is not { } asked || asked > cap)
                ? existing.MaxRunCostUsd
                : updated.MaxRunCostUsd
        };
        drafts.Add(TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty, draft);
        return Ok(new { versionId = draft.VersionId.Value });
    }

    // The definition an update of the agent asks for, validated and not saved; or the refusal.
    private async Task<(AgentDefinition? Existing, AgentDefinition? Updated, IActionResult? Refusal)> BuildAgentUpdateAsync(
        Guid agentId, SaveAgentRequest request, CancellationToken cancellationToken)
    {
        // existing is the effective agent: for a host-defined agent the host definition with this tenant's customization.
        var existing = await _agents.GetAsync(
            new AgentId(agentId), TenantId,
            cancellationToken: cancellationToken);
        if (existing is null)
        {
            return (null, null, NotFound());
        }

        var hostDefined = AgentOverlayRegistry.IsHostDefined(existing);
        if (hostDefined)
        {
            // An edit of a host-defined agent is stored as this tenant's override (a field-level patch); the shared
            // definition is never rewritten. The name is how the platform finds the agent, so it stays the host's.
            if (_agents is not AgentOverlayRegistry)
            {
                return (null, null, Conflict(new { message = "This host does not support customizing host-defined agents." }));
            }

            if (!string.Equals(request.Name?.Trim(), existing.Name, StringComparison.Ordinal))
            {
                return (null, null, BadRequest(new { message = "The name of a host-defined agent cannot be changed." }));
            }
        }
        else if (!existing.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, NotFound());
        }

        if (SecretBindingGuard.RequiresSecretsPermission(request.SystemPrompt, existing.SystemPrompt) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return (null, null, AccessResponses.PermissionRequired(LariPermissions.SecretsManage, "A prompt that reads a tenant secret also requires it, because the model receives the value and can repeat it."));
        }

        var executionKind = NormalizeExecutionKind(request.ExecutionKind, existing.ExecutionKind);
        // The built-in DefaultAgent may stay "automatic": no provider and no model, resolved per tenant at run time.
        var allowAutomatic = hostDefined && existing.Kind == AgentKind.BuiltInDefaultOrchestrator;
        var validation = await ValidateAgentAsync(request, executionKind, cancellationToken, allowAutomatic)
            ?? await ValidateAgentCeilingsAsync(request, executionKind, existing, cancellationToken);
        if (validation is not null)
        {
            return (null, null, BadRequest(new { message = validation }));
        }
        var isLari = executionKind == AgentExecutionKinds.Lari;

        var tools = await ResolveToolsAsync(request.ToolNames, cancellationToken);
        if (tools is null)
        {
            return (null, null, BadRequest(new { message = "One or more tools do not exist." }));
        }

        var knowledgeBases = await ResolveKnowledgeBasesAsync(
            request.KnowledgeBases,
            cancellationToken);
        if (knowledgeBases is null)
        {
            return (null, null, BadRequest(new
            {
                message = "One or more collections do not exist or are disabled."
            }));
        }

        var delegationTargets = await ResolveDelegationTargetsAsync(
            request.DelegationTargetNames,
            cancellationToken,
            excludeAgentId: existing.Id);
        if (delegationTargets is null)
        {
            return (null, null, BadRequest(new
            {
                message = "One or more delegation agents do not exist in this tenant, or the agent was referenced as its own delegation target."
            }));
        }

        var policies = await ResolvePolicyBindingsAsync(request, cancellationToken);
        if (policies is null)
        {
            return (null, null, BadRequest(new
            {
                message = "One or more RAG/memory policies do not exist in this tenant."
            }));
        }

        var skillBindings = await ResolveSkillBindingsAsync(
            request.SkillBindings,
            cancellationToken,
            existing.SkillBindings);
        if (skillBindings is null)
        {
            return (null, null, BadRequest(new
            {
                message = "One or more selected skills do not exist in this tenant."
            }));
        }

        var hooks = await ResolveHooksAsync(request.Hooks, cancellationToken);
        if (hooks.Error is not null)
        {
            return (null, null, hooks.Error);
        }

        var providerOptions = await ResolveProviderOptionsAsync(request, isLari, cancellationToken);
        if (providerOptions.Error is not null)
        {
            return (null, null, BadRequest(new { message = providerOptions.Error }));
        }

        var fallbackModels = await ResolveFallbackModelsAsync(request, isLari, cancellationToken);
        if (fallbackModels.Error is not null)
        {
            return (null, null, BadRequest(new { message = fallbackModels.Error }));
        }

        if (await ValidateAuxiliaryModelsAsync(request, isLari, cancellationToken) is { } auxiliaryProblem)
        {
            return (null, null, BadRequest(new { message = auxiliaryProblem }));
        }

        var resolvedClientName = isLari ? FindModelProvider(request.ChatClientName)?.Name ?? string.Empty : string.Empty;
        // null keeps the stored settings while the provider is unchanged; a map (even an empty one) replaces them. The
        // settings belong to the provider they were validated against, so a new provider, or a CLI agent, starts clean.
        var providerUnchanged = isLari
            && string.Equals(existing.ChatClientName, resolvedClientName, StringComparison.OrdinalIgnoreCase);

        var updated = existing with
        {
            // null keeps the stored hooks (including code-defined ones); a list, even an empty one, replaces them.
            Hooks = request.Hooks is null ? existing.Hooks : hooks.Hooks ?? [],
            VersionId = AgentVersionId.Create(),
            Name = request.Name!.Trim(),
            Description = request.Description.Trim(),
            SystemPrompt = request.SystemPrompt?.Trim() ?? string.Empty,
            ExecutionKind = executionKind,
            ExecutionProfileId = isLari ? null : request.ExecutionProfileId?.Trim(),
            ProviderConnectionId = isLari ? null : request.ProviderConnectionId?.Trim(),
            ChatClientName = resolvedClientName,
            ModelId = request.ModelId?.Trim() ?? string.Empty,
            // null keeps the stored reserve models, a list (even an empty one) replaces them. A CLI agent has none.
            FallbackModels = !isLari ? [] : fallbackModels.Models ?? existing.FallbackModels,
            Temperature = request.Temperature,
            TopP = request.TopP,
            TopK = request.TopK,
            MaxOutputTokens = request.MaxOutputTokens,
            // null keeps the stored limit, ClearMaxIterations goes back to the host's limit.
            MaxIterations = request.ClearMaxIterations == true ? null : request.MaxIterations ?? existing.MaxIterations,
            // null keeps the stored schema, so an older client that does not send the member never drops it;
            // ClearResponseSchema removes it. A CLI agent has no native response schema, so switching to one clears it.
            ResponseSchema = !isLari || request.ClearResponseSchema == true
                ? null
                : request.ResponseSchema is null ? existing.ResponseSchema : ToResponseSchema(request.ResponseSchema),
            IsEnabled = request.IsEnabled,
            DisabledChannels = request.DisabledChannels is null
                ? existing.DisabledChannels
                : request.DisabledChannels.Select(channel => channel.Trim().ToLowerInvariant()).Distinct().ToArray(),
            ReplyLanguage = NormalizeOptional(request.ReplyLanguage) ?? existing.ReplyLanguage,
            MaxToolCalls = request.ClearMaxToolCalls == true ? null : request.MaxToolCalls ?? existing.MaxToolCalls,
            MaxRunSeconds = request.ClearMaxRunSeconds == true ? null : request.MaxRunSeconds ?? existing.MaxRunSeconds,
            MaxRunCostUsd = request.ClearMaxRunCostUsd == true ? null : request.MaxRunCostUsd ?? existing.MaxRunCostUsd,
            MaxDelegationDepth = request.ClearMaxDelegationDepth == true ? null : request.MaxDelegationDepth ?? existing.MaxDelegationDepth,
            MaxToolSeconds = request.ClearMaxToolSeconds == true ? null : request.MaxToolSeconds ?? existing.MaxToolSeconds,
            // null keeps the stored limits; an empty list removes them.
            ToolLimits = request.ToolLimits ?? existing.ToolLimits,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier),
            // null keeps the stored value, Clear* removes it. A CLI agent has no native reasoning options.
            ReasoningEffort = !isLari || request.ClearReasoningEffort == true
                ? null
                : ParseOptionalEnum<ReasoningEffort>(request.ReasoningEffort) ?? existing.ReasoningEffort,
            ReasoningOutput = !isLari || request.ClearReasoningOutput == true
                ? null
                : ParseOptionalEnum<ReasoningOutput>(request.ReasoningOutput) ?? existing.ReasoningOutput,
            TimeContext = isLari ? ParseOptionalEnum<AgentTimeContext>(request.TimeContext) ?? existing.TimeContext : AgentTimeContext.None,
            AllowCodeExecution = isLari && (request.AllowCodeExecution ?? existing.AllowCodeExecution),
            TaskBudgetTokens = !isLari || request.ClearTaskBudget == true ? null : request.TaskBudgetTokens ?? existing.TaskBudgetTokens,
            Outcome = !isLari || request.ClearOutcome == true
                ? null
                : request.Outcome is null ? existing.Outcome : ToOutcome(request.Outcome),
            AllowSelfDelegation = isLari && (request.AllowSelfDelegation ?? existing.AllowSelfDelegation),
            AllowDelegationContinuation = isLari && (request.AllowDelegationContinuation ?? existing.AllowDelegationContinuation),
            AllowProblemReports = isLari && (request.AllowProblemReports ?? existing.AllowProblemReports),
            AllowPlans = isLari && (request.AllowPlans ?? existing.AllowPlans),
            SelfDelegationModels = !isLari ? []
                : request.SelfDelegationModels is null ? existing.SelfDelegationModels : Normalize(request.SelfDelegationModels, []),
            ToolExposureMode = !isLari || request.ClearToolExposureMode == true
                ? null
                : ParseOptionalEnum<ToolExposureMode>(request.ToolExposureMode) ?? existing.ToolExposureMode,
            ProviderOptions = request.ProviderOptions is not null
                ? providerOptions.Options
                : providerUnchanged ? existing.ProviderOptions : null,
            DelegationMode = ResolveDelegation(request, existing).Mode,
            Tools = tools,
            SkillBindings = skillBindings,
            KnowledgeBases = knowledgeBases,
            DelegationTargets = delegationTargets,
            AutoDelegateToAllAgents = ResolveDelegation(request, existing).AutoDelegate,
            RagPolicyId = policies.Value.RagPolicyId,
            MemoryPolicyId = policies.Value.MemoryPolicyId,
            Tags = Normalize(request.Tags, []),
            Risk = request.Risk ?? existing.Risk,
            RequiresApproval = request.RequiresApproval ?? existing.RequiresApproval,
            RequiredRoles = request.RequiredRoles is null
                ? existing.RequiredRoles
                : Normalize(request.RequiredRoles, []),
            RequiredProfiles = request.RequiredProfiles is null
                ? existing.RequiredProfiles
                : Normalize(request.RequiredProfiles, []),
            // The store picks an agent's current version by the latest CreatedAt, so the new version needs a later one than the
            // version it replaces (a repeated value left the old version current); the moment the agent was first created is kept apart.
            CreatedAt = NextVersionTime(existing.CreatedAt),
            OriginalCreatedAt = existing.OriginalCreatedAt ?? existing.CreatedAt
        };

        if (hostDefined)
        {
            // Identity, the routing contract and the delegation mode are the host's; everything else the request changed is
            // saved as this tenant's override.
            updated = updated with
            {
                Id = existing.Id,
                VersionId = existing.VersionId,
                TenantId = existing.TenantId,
                Name = existing.Name,
                Kind = existing.Kind,
                OwnerModule = existing.OwnerModule,
                DelegationMode = existing.DelegationMode,
                AutoDelegateToAllAgents = existing.AutoDelegateToAllAgents,
                CreatedAt = existing.CreatedAt,
                OriginalCreatedAt = existing.OriginalCreatedAt
            };
        }

        return (existing, updated, null);
    }

    /// <summary>What a saved agent asks for that will not happen at run time, in words for the person who saved it.</summary>
    private async ValueTask<IReadOnlyList<string>> AgentSaveWarningsAsync(AgentDefinition agent, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        if (await ModelUnavailableWarningAsync(agent, cancellationToken) is { } unavailable)
        {
            warnings.Add(unavailable);
        }

        warnings.AddRange(await SamplingWarningsAsync(agent, cancellationToken));
        return warnings;
    }

    /// <summary>A warning when the provider refuses the agent's model although its catalog lists it; null when it answers or cannot be asked.</summary>
    private async ValueTask<string?> ModelUnavailableWarningAsync(AgentDefinition agent, CancellationToken cancellationToken)
    {
        if (agent.ExecutionKind != AgentExecutionKinds.Lari
            || string.IsNullOrWhiteSpace(agent.ModelId)
            || string.IsNullOrWhiteSpace(agent.ChatClientName)
            || HttpContext.RequestServices.GetService<IModelAvailabilityService>() is not { } availability)
        {
            return null;
        }

        var result = await availability.CheckAsync(TenantId, agent.ChatClientName, agent.ModelId, cancellationToken);
        return result.Status == ModelAvailabilityStatus.Unavailable
            ? $"Model '{agent.ModelId}' is not available for this account, so runs of this agent will fail. {result.Reason}"
            : null;
    }

    private async ValueTask<IReadOnlyList<string>> SamplingWarningsAsync(AgentDefinition agent, CancellationToken cancellationToken)
    {
        string?[] set =
        [
            agent.Temperature is null ? null : "temperature",
            agent.TopP is null ? null : "top P",
            agent.TopK is null ? null : "top K"
        ];
        var named = set.OfType<string>().ToArray();
        if (named.Length == 0 || FindModelProvider(agent.ChatClientName) is not { } module)
        {
            return [];
        }

        var advisor = HttpContext.RequestServices.GetServices<ISamplingParameterAdvisor>()
            .FirstOrDefault(candidate => candidate.ModuleName.Equals(module.Name, StringComparison.OrdinalIgnoreCase));
        if (advisor is null)
        {
            return [];
        }

        var reasoningRequested = agent.ReasoningEffort != ReasoningEffort.None
            && (agent.ReasoningEffort is not null || agent.ReasoningOutput is not null);
        var reason = advisor.SamplingRefusal(
            agent.ModelId, await ResolveProviderValuesAsync(module, cancellationToken), reasoningRequested);
        return reason is null
            ? []
            : [$"The {string.Join(", ", named)} of this agent will not be applied because {reason}."];
    }

    /// <summary>The creation time of a new agent version: now, and always later than the version it replaces (a clock step back cannot reorder versions).</summary>
    private static DateTimeOffset NextVersionTime(DateTimeOffset previous)
    {
        var now = DateTimeOffset.UtcNow;
        return now > previous ? now : previous.AddTicks(1);
    }

    /// <summary>
    /// Saves the edit of a host-defined agent as this tenant's field-level override: only the fields that differ from the host
    /// definition are stored. An edit that leaves nothing different removes the override.
    /// </summary>
    private async Task<IActionResult> SaveHostAgentOverrideAsync(
        AgentDefinition effective,
        AgentDefinition edited,
        CancellationToken cancellationToken)
    {
        var overlay = (AgentOverlayRegistry)_agents;
        var host = await overlay.GetHostAsync(effective.Id, TenantId, cancellationToken);
        if (host is null)
        {
            return NotFound();
        }

        var patch = AgentOverrideMerger.Diff(host, edited);
        var current = await overlay.Overrides.GetAsync(TenantId, host.Id.Value, cancellationToken);
        AgentOverride? saved = null;
        if (patch.Count == 0)
        {
            if (current is not null)
            {
                await overlay.Overrides.DeleteAsync(TenantId, host.Id.Value, cancellationToken);
                await RecordAgentOverrideAuditAsync(
                    SecurityAuditAction.AgentOverrideReset, host,
                    "Customization removed: the saved values match the host definition.", cancellationToken);
            }
        }
        else
        {
            saved = new AgentOverride(
                TenantId,
                host.Id.Value,
                patch,
                (current?.Revision ?? 0) + 1,
                DateTimeOffset.UtcNow,
                User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown");
            await overlay.Overrides.UpsertAsync(saved, cancellationToken);
            await RecordAgentOverrideAuditAsync(
                SecurityAuditAction.AgentOverrideSet, host,
                $"Customized fields: {string.Join(", ", patch.Keys)}.", cancellationToken);
        }

        var result = saved is null ? host : AgentOverrideMerger.Apply(host, saved);
        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        var tenantAgents = (await _agents.ListAsync(TenantId, cancellationToken)).ToArray();
        return Ok(await ToAgentResponseAsync(
            result, defaults, tenantAgents, cancellationToken, await AgentSaveWarningsAsync(result, cancellationToken)));
    }

    private Task RecordAgentOverrideAuditAsync(
        SecurityAuditAction action, AgentDefinition agent, string detail, CancellationToken cancellationToken)
        => RecordAgentAuditAsync(action, agent, detail, cancellationToken);

    private async Task RecordAgentAuditAsync(
        SecurityAuditAction action, AgentDefinition agent, string detail, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        await _securityAudit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                TenantId,
                userId,
                agent.Name,
                action,
                detail,
                DateTimeOffset.UtcNow),
            cancellationToken);
    }

    /// <summary>
    /// <c>POST api/admin/agents/{agentId}/reset</c> (policy <c>lari.agents.manage</c>). Re-applies the registered library default of the module that
    /// owns the agent and returns <c>200</c> with the agent response. Errors: <c>501</c> when the agent store is read-only; <c>404</c> when the agent
    /// does not exist or belongs to another tenant; <c>409</c> when the agent has no module with a library default.
    /// </summary>
    /// <param name="agentId">The id of the agent.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpPost("agents/{agentId:guid}/reset")]
    public async Task<IActionResult> ResetAgentToModuleDefault(
        Guid agentId,
        CancellationToken cancellationToken)
    {
        if (_agents is not IMutableAgentRegistry mutable)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var existing = await _agents.GetAsync(
            new AgentId(agentId), TenantId,
            cancellationToken: cancellationToken);
        if (existing is null
            || !existing.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        var tenantAgents = await _agents.ListAsync(TenantId, cancellationToken);
        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        var defaultAgent = _moduleAgentCustomization.FindDefault(existing, defaults);
        if (defaultAgent is null)
        {
            return Conflict(new
            {
                message = "This agent is not owned by a module with a registered library default."
            });
        }

        var reset = _moduleAgentCustomization.ApplyDefault(
            existing,
            defaultAgent,
            defaults,
            tenantAgents);
        await mutable.RegisterAsync(reset, cancellationToken);
        await RecordAgentAuditAsync(
            SecurityAuditAction.AgentOverrideReset, reset, "Reset to the module default.", cancellationToken);

        var refreshedAgents = tenantAgents
            .Select(agent => agent.Id == reset.Id ? reset : agent)
            .ToArray();
        return Ok(ToAgentResponse(reset, defaults, refreshedAgents, await LoadCustomizationsAsync(cancellationToken)));
    }

    /// <summary>
    /// "Reset to default": removes the customization of an agent and returns it to what its owner defined. For an agent the
    /// host defines it deletes this tenant's override (204; 404 when it was not customized). For a module agent it restores the
    /// module's library default, like <c>POST agents/{id}/reset</c> (204). An agent created in this tenant has nothing to reset (409).
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpDelete("agents/{agentId:guid}/override")]
    public async Task<IActionResult> ResetAgentOverride(Guid agentId, CancellationToken cancellationToken)
    {
        var existing = await _agents.GetAsync(
            new AgentId(agentId), TenantId,
            cancellationToken: cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        if (AgentOverlayRegistry.IsHostDefined(existing))
        {
            if (_agents is not AgentOverlayRegistry overlay)
            {
                return Conflict(new { message = "This host does not support customizing host-defined agents." });
            }

            var host = await overlay.GetHostAsync(existing.Id, TenantId, cancellationToken);
            if (host is null
                || !await overlay.Overrides.DeleteAsync(TenantId, host.Id.Value, cancellationToken))
            {
                return NotFound(new { message = "This agent is not customized." });
            }

            await RecordAgentOverrideAuditAsync(
                SecurityAuditAction.AgentOverrideReset, host,
                "Reset to the host definition.", cancellationToken);
            return NoContent();
        }

        if (!existing.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        var tenantAgents = await _agents.ListAsync(TenantId, cancellationToken);
        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        var defaultAgent = _moduleAgentCustomization.FindDefault(existing, defaults);
        if (defaultAgent is null)
        {
            return Conflict(new { message = "This agent was created in this tenant, so it has no default to return to." });
        }

        var effectiveDefault = _moduleAgentCustomization.ApplyDefault(existing, defaultAgent, defaults, tenantAgents);
        if (!_moduleAgentCustomization.IsCustomized(existing, effectiveDefault))
        {
            return NotFound(new { message = "This agent is not customized." });
        }

        if (_agents is not IMutableAgentRegistry mutable)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        await mutable.RegisterAsync(effectiveDefault, cancellationToken);
        await RecordAgentOverrideAuditAsync(
            SecurityAuditAction.AgentOverrideReset, existing,
            "Reset to the module default.", cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// <c>DELETE api/admin/agents/{agentId}</c> (policy <c>lari.agents.manage</c>). Deletes a tenant agent and returns <c>204</c>. Errors:
    /// <c>501</c> when the agent store is read-only; <c>409</c> for a host-defined agent (disable it instead); <c>404</c> when nothing was deleted.
    /// </summary>
    /// <param name="agentId">The id of the agent.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpDelete("agents/{agentId:guid}")]
    public async Task<IActionResult> DeleteAgent(
        Guid agentId,
        CancellationToken cancellationToken)
    {
        if (_agents is not IMutableAgentRegistry mutable)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var target = await _agents.GetAsync(new AgentId(agentId), TenantId, cancellationToken: cancellationToken);
        if (target is not null && AgentOverlayRegistry.IsHostDefined(target))
        {
            return Conflict(new { message = "A host-defined agent cannot be deleted. Disable it instead." });
        }

        if (!await mutable.DeleteAsync(new AgentId(agentId), TenantId, cancellationToken))
        {
            return NotFound();
        }

        if (target is not null)
        {
            await RecordAgentAuditAsync(SecurityAuditAction.AgentDeleted, target, "Agent deleted.", cancellationToken);
        }

        return NoContent();
    }

    /// <summary>
    /// <c>GET api/admin/agent-limits</c> (policy <c>lari.agents.manage</c>). Returns <c>200</c> with the ceilings an agent is validated against,
    /// the run limits used when an agent sets none and the organization's own (<c>organization</c>), which an agent cannot exceed.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agent-limits")]
    public async Task<IActionResult> GetAgentLimits(CancellationToken cancellationToken)
    {
        var runtime = HttpContext?.RequestServices.GetService<Lari.AI.Core.Runs.Domain.RuntimeLimits>()
            ?? Lari.AI.Core.Runs.Domain.RuntimeLimits.Default;
        var organization = (await _settings.GetAsync(TenantId, cancellationToken))?.RunLimits;
        return Ok(new
        {
            organization = new
            {
                maxToolCalls = organization?.MaxToolCalls,
                maxRunSeconds = organization?.MaxRunSeconds,
                maxRunCostUsd = organization?.MaxRunCostUsd,
                maxDelegationDepth = organization?.MaxDelegationDepth,
                maxToolSeconds = organization?.MaxToolSeconds
            },
            maxNameLength = AgentInputLimits.MaxNameLength,
            maxDescriptionLength = AgentInputLimits.MaxDescriptionLength,
            maxSystemPromptLength = await MaxSystemPromptLengthAsync(cancellationToken),
            maxOutputTokens = AgentInputLimits.MaxOutputTokens,
            maxIterations = AgentInputLimits.MaxIterations,
            maxToolCalls = AgentInputLimits.MaxToolCalls,
            defaultMaxIterations = runtime.MaxIterations,
            defaultMaxToolCalls = runtime.MaxToolCalls,
            maxToolSeconds = Lari.AI.Core.Identity.Configuration.TenantRunLimits.MaxToolSecondsCeiling,
            maxToolLimitCalls = Lari.AI.Core.Agents.Domain.AgentToolLimit.MaxCallsCeiling
        });
    }

    private async ValueTask<int> MaxSystemPromptLengthAsync(CancellationToken cancellationToken)
        => (await _settings.GetAsync(TenantId, cancellationToken))?.RunLimits.MaxSystemPromptLength
            ?? AgentInputLimits.MaxSystemPromptLength;

    /// <summary>
    /// <c>GET api/admin/run-limits</c> (policy <c>lari.agents.manage</c>). Returns <c>200</c> with the run limits of the organization
    /// (<c>limits</c>; an empty value follows the host) and the host's own (<c>host</c>).
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("run-limits")]
    public async Task<IActionResult> GetRunLimits(CancellationToken cancellationToken)
        => Ok(ToRunLimitsResponse((await _settings.GetAsync(TenantId, cancellationToken))?.RunLimits ?? new()));

    /// <summary>
    /// <c>PUT api/admin/run-limits</c> (policy <c>lari.system.configure</c>). Replaces the run limits of the organization and returns
    /// <c>200</c> in the shape of the read. Returns <c>400</c> with <c>message</c> when a value is out of range.
    /// </summary>
    /// <param name="request">The limits; a null value follows the host.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpPut("run-limits")]
    public async Task<IActionResult> UpdateRunLimits(
        [FromBody] Lari.AI.Core.Identity.Configuration.TenantRunLimits request,
        CancellationToken cancellationToken)
    {
        var problem = request.Validate();
        if (problem is not null)
        {
            return BadRequest(new { message = problem });
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var current = await _settings.GetAsync(TenantId, cancellationToken);
        await _settings.UpsertAsync(
            current with { RunLimits = request, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = userId ?? "unknown" },
            cancellationToken);
        await _securityAudit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                TenantId,
                userId,
                "agent-run-limits",
                SecurityAuditAction.AgentRunLimitsChanged,
                "Run limits of the agents changed.",
                DateTimeOffset.UtcNow),
            cancellationToken);
        return Ok(ToRunLimitsResponse(request));
    }

    private object ToRunLimitsResponse(Lari.AI.Core.Identity.Configuration.TenantRunLimits limits)
    {
        var host = HttpContext?.RequestServices.GetService<Lari.AI.Core.Runs.Domain.RuntimeLimits>()
            ?? Lari.AI.Core.Runs.Domain.RuntimeLimits.Default;
        return new
        {
            limits,
            host = new
            {
                maxToolCalls = host.MaxToolCalls,
                maxRunSeconds = host.MaxExecutionDuration > TimeSpan.Zero ? (int?)host.MaxExecutionDuration.TotalSeconds : null,
                maxRunCostUsd = host.MaxRunCostUsd,
                maxDelegationDepth = host.MaxDelegationDepth,
                maxToolSeconds = host.MaxIndividualToolDuration > TimeSpan.Zero ? (int?)host.MaxIndividualToolDuration.TotalSeconds : null,
                maxParallelToolCalls = host.MaxParallelToolCalls,
                maxParallelDelegations = host.MaxParallelDelegations,
                maxChildAgents = host.MaxChildAgents,
                maxActiveSkills = host.MaxActiveSkillsPerConversation,
                modelCallRetries = host.ModelCallRetries,
                maxSystemPromptLength = AgentInputLimits.MaxSystemPromptLength
            },
            maxSystemPromptLengthCeiling = Lari.AI.Core.Identity.Configuration.TenantRunLimits.MaxSystemPromptLengthCeiling
        };
    }

    /// <summary>
    /// <c>GET api/admin/agent-references</c> (policy <c>lari.agents.manage</c>). Returns <c>200</c> with the id and name of what an agent
    /// may point to (<c>ragPolicies</c>, <c>memoryPolicies</c>, <c>collections</c>, <c>accessProfiles</c>), so someone who manages agents
    /// but not those settings can still read what an agent uses. Nothing else of them is returned.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agent-references")]
    public async Task<IActionResult> GetAgentReferences(CancellationToken cancellationToken)
        => Ok(new
        {
            ragPolicies = (await _ragPolicies.ListAsync(TenantId, cancellationToken))
                .Select(policy => new { id = policy.Id, name = policy.Name }),
            memoryPolicies = (await _memoryPolicyTemplates.ListAsync(TenantId, cancellationToken))
                .Select(policy => new { id = policy.Id, name = policy.Name }),
            collections = (await _ragCatalog.ListCollectionsAsync(TenantId, cancellationToken))
                .Where(collection => collection.IsEnabled)
                .Select(collection => new { id = collection.VectorStoreName, name = collection.Name }),
            accessProfiles = (await _access.ListAsync(TenantId, cancellationToken))
                .Select(view => new { id = view.Profile.Id, name = view.Profile.Name })
        });

    /// <summary>The most versions <c>GET api/admin/agents/{agentId}/versions</c> returns.</summary>
    public const int MaxAgentVersions = 50;

    /// <summary>
    /// <c>GET api/admin/agents/{agentId}/versions</c> (policy <c>lari.agents.manage</c>). Returns <c>200</c> with the newest
    /// <see cref="MaxAgentVersions"/> saved versions of a tenant agent, newest first: <c>versionId</c>, <c>savedAt</c>,
    /// <c>savedBy</c>, <c>changedFields</c> (against the version before it) and <c>changes</c>, each with the <c>field</c> and
    /// its <c>before</c> and <c>after</c> values as JSON. Returns <c>404</c> when the agent does not exist,
    /// <c>409</c> for a host-defined agent (its changes are an override, which keeps no versions) and <c>501</c> when the agent
    /// store keeps no history.
    /// </summary>
    /// <param name="agentId">The id of the agent.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agents/{agentId:guid}/versions")]
    public async Task<IActionResult> ListAgentVersions(Guid agentId, CancellationToken cancellationToken)
    {
        if (_agents is not IAgentVersionHistory history)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var current = await _agents.GetAsync(new AgentId(agentId), TenantId, cancellationToken: cancellationToken);
        if (current is null)
        {
            return NotFound();
        }

        if (AgentOverlayRegistry.IsHostDefined(current))
        {
            return Conflict(new { message = "A host-defined agent keeps no versions. Reset it instead." });
        }

        var versions = await history.ListVersionsAsync(new AgentId(agentId), TenantId, cancellationToken);
        return Ok(versions.Take(MaxAgentVersions).Select((version, index) => new
        {
            versionId = version.VersionId.Value,
            savedAt = version.CreatedAt,
            savedBy = version.UpdatedBy,
            isCurrent = version.VersionId == current.VersionId,
            changedFields = index + 1 < versions.Count ? ChangedAgentFields(versions[index + 1], version) : [],
            changes = index + 1 < versions.Count ? AgentFieldChanges(versions[index + 1], version) : []
        }));
    }

    /// <summary>
    /// <c>POST api/admin/agents/{agentId}/versions/{versionId}/restore</c> (policy <c>lari.agents.manage</c>). Saves a copy of an
    /// earlier version as the newest one and returns <c>200</c> with the agent response. Errors as the version list, plus <c>404</c>
    /// for an unknown version.
    /// </summary>
    /// <param name="agentId">The id of the agent.</param>
    /// <param name="versionId">The version to go back to.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpPost("agents/{agentId:guid}/versions/{versionId:guid}/restore")]
    public async Task<IActionResult> RestoreAgentVersion(Guid agentId, Guid versionId, CancellationToken cancellationToken)
    {
        if (_agents is not IMutableAgentRegistry mutable)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var current = await _agents.GetAsync(new AgentId(agentId), TenantId, cancellationToken: cancellationToken);
        if (current is null || !string.Equals(current.TenantId, TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        if (AgentOverlayRegistry.IsHostDefined(current))
        {
            return Conflict(new { message = "A host-defined agent keeps no versions. Reset it instead." });
        }

        var version = await _agents.GetAsync(new AgentId(agentId), TenantId, new AgentVersionId(versionId), cancellationToken);
        if (version is null || version.VersionId.Value != versionId)
        {
            return NotFound();
        }

        var restored = version with
        {
            VersionId = AgentVersionId.Create(),
            CreatedAt = DateTimeOffset.UtcNow,
            OriginalCreatedAt = current.OriginalCreatedAt ?? current.CreatedAt,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier)
        };
        await mutable.RegisterAsync(restored, cancellationToken);
        await RecordAgentAuditAsync(
            SecurityAuditAction.AgentUpdated, restored, $"Restored version {versionId}.", cancellationToken);

        var defaults = await _moduleAgentCustomization.GetDefaultsAsync(TenantId, cancellationToken);
        var tenantAgents = (await _agents.ListAsync(TenantId, cancellationToken)).ToArray();
        return Ok(await ToAgentResponseAsync(
            restored, defaults, tenantAgents, cancellationToken, await AgentSaveWarningsAsync(restored, cancellationToken)));
    }

    /// <summary>The API names of the fields that differ between two versions of an agent.</summary>
    private static IEnumerable<object> AgentFieldChanges(AgentDefinition before, AgentDefinition after)
    {
        var old = AgentOverrideMerger.Diff(after, before);
        var now = AgentOverrideMerger.Diff(before, after);
        return ChangedAgentFields(before, after).Select(field => (object)new
        {
            field,
            before = ValueOf(old, before, field),
            after = ValueOf(now, after, field)
        });

        // The name, and a description that differs only in spacing, are not in the difference of overridable fields.
        static string? ValueOf(IReadOnlyDictionary<string, string> patch, AgentDefinition version, string field)
            => patch.TryGetValue(field, out var json) ? json
                : field == "name" ? System.Text.Json.JsonSerializer.Serialize(version.Name)
                : field == "description" ? System.Text.Json.JsonSerializer.Serialize(version.Description)
                : null;
    }

    private static List<string> ChangedAgentFields(AgentDefinition before, AgentDefinition after)
    {
        var changed = AgentOverrideMerger.Diff(before, after).Keys.ToList();
        if (!string.Equals(before.Name, after.Name, StringComparison.Ordinal))
        {
            changed.Insert(0, "name");
        }

        if (!string.Equals(before.Description, after.Description, StringComparison.Ordinal) && !changed.Contains("description"))
        {
            changed.Add("description");
        }

        return changed;
    }

    /// <summary>
    /// <c>GET api/admin/tools</c> (policy <c>lari.agents.manage</c>). Returns <c>200</c> with the tools of the tenant: <c>name</c>,
    /// <c>displayName</c>, <c>source</c> (<c>Api</c>, <c>Mcp</c> or <c>Local</c>), <c>ownerModule</c>, description, risk, approval flag and the
    /// roles and permissions the tool requires.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("tools")]
    public async Task<IActionResult> ListTools(CancellationToken cancellationToken)
    {
        var tools = await ListToolsForTenantAsync(cancellationToken);
        var apiTools = (await _integrations.ListApiToolsAsync(
                TenantId,
                cancellationToken))
            .ToDictionary(
                tool => tool.ExposedName,
                StringComparer.OrdinalIgnoreCase);
        var mcpTools = (await _integrations.ListMcpServersAsync(
                TenantId,
                cancellationToken))
            .SelectMany(server => server.Tools.Select(tool => new
            {
                tool.ExposedName,
                DisplayName = $"{server.Name} / {tool.SourceName}"
            }))
            .ToDictionary(
                tool => tool.ExposedName,
                StringComparer.OrdinalIgnoreCase);
        return Ok(tools.Select(tool => new
        {
            tool.Name,
            displayName = apiTools.TryGetValue(tool.Name, out var apiTool)
                ? apiTool.Name
                : mcpTools.TryGetValue(tool.Name, out var mcpTool)
                    ? mcpTool.DisplayName
                    : tool.Name,
            source = apiTools.ContainsKey(tool.Name)
                ? "Api"
                : mcpTools.ContainsKey(tool.Name)
                    ? "Mcp"
                    : "Local",
            ownerModule = tool.OwnerModule,
            tool.Description,
            tool.Risk,
            tool.RequiresApproval,
            tool.RequiredRoles,
            tool.RequiredPermissions
        }));
    }

    /// <summary>
    /// <c>GET api/admin/budgets</c> (policy <c>lari.billing.manage</c>). Returns <c>200</c> with the budgets of the tenant.
    /// </summary>
    [Authorize(Policy = LariPermissions.BillingManage)]
    [HttpGet("budgets")]
    public async Task<IActionResult> ListBudgets(
        CancellationToken cancellationToken, [FromServices] IEnumerable<ICompanyViewRestriction>? restrictions = null)
        => await CompanyViewRefusalAsync(restrictions, cancellationToken) ?? Ok(await _budgets.ListAsync(TenantId, cancellationToken));

    /// <summary>
    /// <c>POST api/admin/budgets</c> (policy <c>lari.billing.manage</c>). Creates a budget with a new id and returns <c>201</c> with it. Returns
    /// <c>400</c> with <c>message</c> when the limit is not above zero, the alert threshold is not above 0 up to 1 (a fraction of the limit), a
    /// currency budget has no currency, a token budget has no token limit or a token limit is not positive, or the user or agent does not belong to
    /// the tenant. A token budget is stored with the currency <c>TOKENS</c>; a currency is upper-cased.
    /// </summary>
    /// <param name="request">The budget to create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.BillingManage)]
    [HttpPost("budgets")]
    public async Task<IActionResult> CreateBudget(
        [FromBody] SaveBudgetRequest request,
        CancellationToken cancellationToken)
    {
        var validation = await ValidateBudgetAsync(request, cancellationToken);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        var budget = ToBudget(Guid.CreateVersion7(), request);
        await _budgets.UpsertAsync(budget, cancellationToken);
        return CreatedAtAction(nameof(ListBudgets), budget);
    }

    /// <summary>
    /// <c>PUT api/admin/budgets/{budgetId}</c> (policy <c>lari.billing.manage</c>). Replaces a budget and returns <c>200</c> with it. Returns
    /// <c>404</c> when the budget does not exist in the tenant and <c>400</c> for the same validation failures as creation.
    /// </summary>
    /// <param name="budgetId">The id of the budget.</param>
    /// <param name="request">The new budget values.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.BillingManage)]
    [HttpPut("budgets/{budgetId:guid}")]
    public async Task<IActionResult> UpdateBudget(
        Guid budgetId,
        [FromBody] SaveBudgetRequest request,
        CancellationToken cancellationToken)
    {
        if (await _budgets.GetAsync(budgetId, TenantId, cancellationToken) is null)
        {
            return NotFound();
        }

        var validation = await ValidateBudgetAsync(request, cancellationToken);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        var budget = ToBudget(budgetId, request);
        await _budgets.UpsertAsync(budget, cancellationToken);
        return Ok(budget);
    }

    /// <summary>
    /// <c>DELETE api/admin/budgets/{budgetId}</c> (policy <c>lari.billing.manage</c>). Returns <c>204</c> when the budget was deleted and
    /// <c>404</c> when it does not exist in the tenant.
    /// </summary>
    /// <param name="budgetId">The id of the budget.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.BillingManage)]
    [HttpDelete("budgets/{budgetId:guid}")]
    public async Task<IActionResult> DeleteBudget(
        Guid budgetId,
        CancellationToken cancellationToken)
        => await _budgets.DeleteAsync(budgetId, TenantId, cancellationToken)
            ? NoContent()
            : NotFound();

    /// <summary>
    /// <c>GET api/admin/budgets/progress</c> (policy <c>lari.billing.manage</c>). Returns <c>200</c> with the usage progress of the budgets of the
    /// tenant.
    /// </summary>
    [Authorize(Policy = LariPermissions.BillingManage)]
    [HttpGet("budgets/progress")]
    public async Task<IActionResult> GetBudgetProgress(
        CancellationToken cancellationToken, [FromServices] IEnumerable<ICompanyViewRestriction>? restrictions = null)
        => await CompanyViewRefusalAsync(restrictions, cancellationToken) ?? Ok(await _budgetProgress.GetReportAsync(TenantId, cancellationToken));

    // Company totals are refused to a caller restricted to a part of the company, whatever permissions they hold.
    private async Task<IActionResult?> CompanyViewRefusalAsync(
        IEnumerable<ICompanyViewRestriction>? restrictions, CancellationToken cancellationToken)
        => await CompanyViewRestriction.AppliesAsync(restrictions, TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken)
            ? StatusCode(StatusCodes.Status403Forbidden, new { code = "company_view_restricted", message = "These figures are of the whole company and you see only your own part of it." })
            : null;

    /// <summary>
    /// <c>GET api/admin/memory-policy</c> (policy <c>lari.knowledge.manage</c>). Returns <c>200</c> with the memory governance policy of the tenant,
    /// or of the agent given by <paramref name="agentId"/>: enabled flag, <c>retentionDays</c> and update stamps. The tenant answer also carries
    /// <c>graphExtraction</c> and <c>embedding</c> (with its effective and pending profile when an embedding guard is registered); an agent answer
    /// has <see langword="null"/> for both.
    /// </summary>
    /// <param name="agentId">The agent to read the policy of; the tenant policy when omitted.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpGet("memory-policy")]
    public async Task<IActionResult> GetMemoryPolicy(
        [FromQuery] Guid? agentId,
        CancellationToken cancellationToken)
    {
        var scopedAgentId = agentId.HasValue ? new AgentId(agentId.Value) : null;
        var policy = await _memoryPolicies.GetAsync(TenantId, scopedAgentId, cancellationToken);
        return Ok(ToMemoryPolicyResponse(policy, scopedAgentId is null, await DescribeEmbeddingAsync(policy, scopedAgentId is null, cancellationToken)));
    }

    /// <summary>
    /// <c>PUT api/admin/memory-policy</c> (policy <c>lari.knowledge.manage</c>). Saves the memory governance policy of the tenant, or of the agent
    /// given by <paramref name="agentId"/>, and returns <c>200</c> in the shape of the read. Errors: <c>400</c> when <c>retentionDays</c> is below 1 or above 36500,
    /// <c>400 graph_extraction_tenant_only</c> or <c>400 embedding_tenant_only</c> when those sections are sent for an agent, <c>400</c> with the code
    /// of the validator when the graph extraction or embedding selection is invalid, and <c>409</c> (with <c>current</c> and <c>requested</c> profiles)
    /// when the embedding guard refuses a change that does not match the stored vectors. A tenant save that omits the graph or embedding section keeps the
    /// stored one; a change of either is written to the security audit.
    /// </summary>
    /// <param name="agentId">The agent to save the policy for; the tenant policy when omitted.</param>
    /// <param name="request">The enabled flag, retention in days and the optional graph extraction and embedding sections.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpPut("memory-policy")]
    public async Task<IActionResult> UpdateMemoryPolicy(
        [FromQuery] Guid? agentId,
        [FromBody] UpdateMemoryPolicyRequest request,
        CancellationToken cancellationToken)
    {
        if (request.RetentionDays is < 1 or > MemoryGovernancePolicy.MaxRetentionDays)
        {
            return BadRequest(new { message = $"RetentionDays must be between 1 and {MemoryGovernancePolicy.MaxRetentionDays} when provided." });
        }

        var scopedAgentId = agentId.HasValue ? new AgentId(agentId.Value) : null;
        if (scopedAgentId is not null && request.GraphExtraction is not null)
        {
            return BadRequest(new
            {
                code = "graph_extraction_tenant_only",
                message = "The memory graph extraction is chosen for the whole tenant: save it without an agent."
            });
        }

        if (scopedAgentId is not null && request.Embedding is not null)
        {
            return BadRequest(new
            {
                code = "embedding_tenant_only",
                message = "The memory embedding is chosen for the whole tenant: save it without an agent."
            });
        }

        // The memory graph extraction and embedding sections belong to the tenant row. A save that does not send one keeps what is stored.
        // Every check (validation and the embedding guard) runs before anything is saved or audited.
        MemoryGraphExtractionPolicy? previousGraph = null;
        MemoryGraphExtractionPolicy? graph = null;
        MemoryEmbeddingPolicy? previousEmbedding = null;
        MemoryEmbeddingPolicy? embedding = null;
        if (scopedAgentId is null)
        {
            var stored = await _memoryPolicies.GetAsync(TenantId, cancellationToken);
            previousEmbedding = stored.Embedding;
            embedding = previousEmbedding;
            if (request.Embedding is { } embeddingRequest)
            {
                var embeddingValidation = await new MemoryEmbeddingSelectionValidator(
                        _moduleRegistry, _moduleEnablement, HttpContext.RequestServices.GetServices<IEmbeddingGeneratorFactory>())
                    .ValidateAsync(TenantId, embeddingRequest, cancellationToken);
                if (!embeddingValidation.IsValid)
                {
                    return BadRequest(new { code = embeddingValidation.Code, message = embeddingValidation.Message });
                }

                embedding = embeddingValidation.Policy;
                if (_embeddingGuard is not null)
                {
                    var check = await _embeddingGuard.CheckAsync(TenantId, embedding, cancellationToken);
                    if (!check.Allowed)
                    {
                        return Conflict(new
                        {
                            code = check.Code,
                            message = check.Message,
                            current = DescribeProfile(check.Current),
                            requested = DescribeProfile(check.Requested)
                        });
                    }
                }
            }

            previousGraph = stored.GraphExtraction;
            graph = previousGraph;
            if (request.GraphExtraction is { } graphRequest)
            {
                var validation = await new MemoryGraphSelectionValidator(
                        _chatClients, _moduleRegistry, _moduleEnablement, HttpContext.RequestServices)
                    .ValidateAsync(TenantId, graphRequest, cancellationToken);
                if (!validation.IsValid)
                {
                    return BadRequest(new { code = validation.Code, message = validation.Message });
                }

                graph = validation.Policy;
            }
        }

        MemoryScope scope;
        if (request.Scope is null)
        {
            scope = (await _memoryPolicies.GetAsync(TenantId, scopedAgentId, cancellationToken)).Scope;
        }
        else if (!Enum.GetNames<MemoryScope>().Contains(request.Scope, StringComparer.OrdinalIgnoreCase)
            || !Enum.TryParse(request.Scope, ignoreCase: true, out scope))
        {
            return BadRequest(new { code = "memory_scope_invalid", message = "Scope must be Shared or Agent." });
        }

        var policy = new MemoryGovernancePolicy(
            TenantId,
            scopedAgentId,
            request.IsEnabled,
            request.RetentionDays.HasValue ? TimeSpan.FromDays(request.RetentionDays.Value) : null,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            graph is { IsDefault: false } ? graph : null,
            embedding is { IsDefault: false } ? embedding : null)
        {
            Scope = scope
        };
        await _memoryPolicies.UpsertAsync(policy, cancellationToken);
        if (scopedAgentId is null
            && !Equals(previousGraph ?? MemoryGraphExtractionPolicy.Inherit, policy.GraphExtraction ?? MemoryGraphExtractionPolicy.Inherit))
        {
            await _securityAudit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(),
                    TenantId,
                    User.FindFirstValue(ClaimTypes.NameIdentifier),
                    "memory-graph-extraction",
                    SecurityAuditAction.MemoryGraphPolicyChanged,
                    System.Text.Json.JsonSerializer.Serialize(
                        new
                        {
                            from = DescribeGraphPolicy(previousGraph),
                            to = DescribeGraphPolicy(policy.GraphExtraction)
                        },
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        }

        if (scopedAgentId is null && !MemoryEmbeddingChangeGuard.SamePolicy(previousEmbedding, policy.Embedding))
        {
            // Resolver caches are per instance: the instance that took the change forgets its answer at once, the others within 30 seconds.
            await _securityAudit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(),
                    TenantId,
                    User.FindFirstValue(ClaimTypes.NameIdentifier),
                    "memory-embedding",
                    SecurityAuditAction.MemoryEmbeddingPolicyChanged,
                    System.Text.Json.JsonSerializer.Serialize(
                        new
                        {
                            from = DescribePolicy(previousEmbedding),
                            to = DescribePolicy(policy.Embedding)
                        },
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        }

        return Ok(ToMemoryPolicyResponse(policy, scopedAgentId is null, await DescribeEmbeddingAsync(policy, scopedAgentId is null, cancellationToken)));
    }

    /// <summary>
    /// <c>GET api/admin/memory-policy/audit</c> (policy <c>lari.knowledge.manage</c>). Returns <c>200</c> with the memory audit entries of the tenant,
    /// optionally of one user, newest first. <paramref name="limit"/> defaults to 50 when it is zero or negative and is capped at 500 per page; <paramref name="offset"/>
    /// skips that many entries, and the headers <c>X-Lari-Has-More</c>, <c>X-Lari-Next-Cursor</c> and <c>X-Lari-Next-Offset</c> say when more exist and where the next page starts; a client that pages sends <paramref name="cursor"/> (the opaque <c>X-Lari-Next-Cursor</c>) instead of an offset.
    /// </summary>
    /// <param name="cursor">The <c>X-Lari-Next-Cursor</c> of the previous page; cannot be combined with an offset.</param>
    /// <param name="userId">Restricts the entries to this user.</param>
    /// <param name="limit">The maximum number of entries.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="offset">How many entries to skip.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpGet("memory-policy/audit")]
    public async Task<IActionResult> ListMemoryAudit(
        [FromQuery] string? userId,
        [FromQuery] int limit,
        CancellationToken cancellationToken,
        [FromQuery] int offset = 0,
        [FromQuery] string? cursor = null)
    {
        var pageSize = limit <= 0 ? 50 : Math.Min(limit, 500);
        var skip = Math.Max(0, offset);
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after = null;
        if (cursor is not null && (skip != 0 || !Lari.AI.Core.Paging.KeysetCursorToken.TryDecode(cursor, out after)))
        {
            return BadRequest(new { message = "The cursor must be the X-Lari-Next-Cursor of a previous page, and cannot be combined with an offset." });
        }

        if (skip + pageSize + 1 > MaxAuditScan)
        {
            return BadRequest(new { message = $"The offset and limit together must stay within {MaxAuditScan - 1} entries." });
        }

        // One more than the page tells whether the list goes on. A cursor reads only the page; an offset (older clients) reads and
        // drops the entries before it, which is why it is bounded.
        // The first page and every cursor page share one total order, (timestamp, id) descending, so the cursor of the first page
        // continues it without a gap or a repeat; only an offset into the list reads the old way.
        var keyset = skip == 0;
        var read = keyset
            ? await _memoryAudit.ListPageAsync(TenantId, userId, after, pageSize + 1, cancellationToken)
            : await _memoryAudit.ListAsync(TenantId, userId, skip + pageSize + 1, cancellationToken);
        var page = keyset ? read.Take(pageSize).ToArray() : read.Skip(skip).Take(pageSize).ToArray();
        var hasMore = keyset ? read.Count > pageSize : read.Count > skip + pageSize;
        Response.Headers["X-Lari-Has-More"] = hasMore ? "true" : "false";
        if (hasMore)
        {
            var last = page[^1];
            Response.Headers["X-Lari-Next-Cursor"] = Lari.AI.Core.Paging.KeysetCursorToken.Encode(last.Timestamp, last.Id);
            if (cursor is null)
            {
                Response.Headers["X-Lari-Next-Offset"] = (skip + pageSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return Ok(page);
    }

    /// <summary>
    /// <c>GET api/admin/memory/ranking-policy</c> (policy <c>lari.knowledge.manage</c>). Returns <c>200</c> with the stored ranking policy of the
    /// tenant or of the agent given by <paramref name="agentId"/>, plus <c>effective</c> (what a search would use and its <c>source</c>:
    /// <c>template</c>, <c>agent</c>, <c>tenant</c> or <c>default</c>), the registered strategies, rerank clients, graph recall state and the limits.
    /// </summary>
    /// <param name="agentId">The agent to read the policy of; the tenant policy when omitted.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpGet("memory/ranking-policy")]
    public async Task<IActionResult> GetMemoryRankingPolicy(
        [FromQuery] Guid? agentId,
        CancellationToken cancellationToken)
    {
        var scopedAgentId = agentId.HasValue ? new AgentId(agentId.Value) : null;
        var policy = await _memoryRankingPolicies.GetAsync(TenantId, scopedAgentId, cancellationToken);
        return Ok(await ToMemoryRankingPolicyResponseAsync(policy, scopedAgentId, cancellationToken));
    }

    /// <summary>
    /// <c>PUT api/admin/memory/ranking-policy</c> (policy <c>lari.knowledge.manage</c>). Saves the ranking policy of the tenant or of the agent
    /// given by <paramref name="agentId"/> and returns <c>200</c> in the shape of the read. Returns <c>400</c> with <c>message</c> when the values
    /// fail the shared memory configuration validation (for example <c>topKPerBackend</c> outside 1 to 50, <c>finalTopK</c> outside 1 to 20 or an
    /// unregistered rerank model).
    /// </summary>
    /// <param name="agentId">The agent to save the policy for; the tenant policy when omitted.</param>
    /// <param name="request">The ranking settings.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpPut("memory/ranking-policy")]
    public async Task<IActionResult> UpdateMemoryRankingPolicy(
        [FromQuery] Guid? agentId,
        [FromBody] UpdateMemoryRankingPolicyRequest request,
        CancellationToken cancellationToken)
    {
        var scopedAgentId = agentId.HasValue ? new AgentId(agentId.Value) : null;
        var policy = new MemoryRankingPolicy(
            TenantId,
            scopedAgentId,
            request.Strategy,
            request.TopKPerBackend,
            request.FinalTopK,
            request.MinScore,
            request.RecencyHalfLifeHours,
            request.ImportanceWeight,
            request.EnableCrossEncoderRerank,
            string.IsNullOrWhiteSpace(request.RerankModelId) ? null : request.RerankModelId.Trim(),
            request.AutoInjectIntoContext,
            request.AutoInjectTokenBudget,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            MemoryConfigValidation.NormalizeTierWeights(request.TierWeights),
            request.RrfK,
            request.RerankCandidates,
            request.AutoInjectUsePreviousMessage,
            request.AutoInjectMinScore);

        // The same rules as the template route: one validation for both.
        var validation = MemoryConfigValidation.Validate(policy.ToConfig(), _chatClients.GetRegisteredClientNames());
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        await _memoryRankingPolicies.UpsertAsync(policy, cancellationToken);
        return Ok(await ToMemoryRankingPolicyResponseAsync(policy, scopedAgentId, cancellationToken));
    }

    /// <summary>
    /// <c>DELETE api/admin/memory/ranking-policy?agentId=</c> (policy <c>lari.knowledge.manage</c>). Removes the agent's own ranking policy,
    /// so it follows the tenant's again, and returns <c>200</c> in the shape of the read. Returns <c>400</c> without an agent id.
    /// </summary>
    /// <param name="agentId">The agent whose own settings are removed.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpDelete("memory/ranking-policy")]
    public async Task<IActionResult> DeleteMemoryRankingPolicy(
        [FromQuery] Guid? agentId,
        CancellationToken cancellationToken)
    {
        if (agentId is not { } id)
        {
            return BadRequest(new { message = "Choose an agent." });
        }

        var scopedAgentId = new AgentId(id);
        await _memoryRankingPolicies.DeleteAsync(TenantId, scopedAgentId, cancellationToken);
        var policy = await _memoryRankingPolicies.GetAsync(TenantId, scopedAgentId, cancellationToken);
        return Ok(await ToMemoryRankingPolicyResponseAsync(policy, scopedAgentId, cancellationToken));
    }

    /// <summary>The longest window of one usage report, in days.</summary>
    public const int MaxUsageReportDays = 400;

    /// <summary>
    /// <c>GET api/admin/analytics/usage</c> (policy <c>lari.usage.read</c>). Returns <c>200</c> with the usage report of the tenant. The window is
    /// <paramref name="since"/> to <paramref name="until"/>, defaulting to the last 30 days ending now. Returns <c>400</c> when <c>since</c> is after
    /// <c>until</c>, when the window is longer than <see cref="MaxUsageReportDays"/> days, or when <paramref name="source"/> is neither <c>auto</c>
    /// nor <c>raw</c>.
    /// </summary>
    /// <param name="since">Start of the window; 30 days before <paramref name="until"/> when omitted.</param>
    /// <param name="until">End of the window; now when omitted.</param>
    /// <param name="source"><c>auto</c> (default) reads rolled-up days from the rollups; <c>raw</c> reads the whole window from the raw stores.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="restrictions">Host rules about who sees only their own part of the company.</param>
    [Authorize(Policy = LariPermissions.UsageRead)]
    [HttpGet("analytics/usage")]
    public async Task<IActionResult> GetUsageAnalytics(
        [FromQuery] DateTimeOffset? since,
        [FromQuery] DateTimeOffset? until,
        [FromQuery] string? source,
        CancellationToken cancellationToken,
        [FromServices] IEnumerable<ICompanyViewRestriction>? restrictions = null)
    {
        if (await CompanyViewRefusalAsync(restrictions, cancellationToken) is { } refused) return refused;
        var effectiveUntil = until ?? DateTimeOffset.UtcNow;
        // An 'until' in the first days of the calendar has no 30 days before it.
        var effectiveSince = since
            ?? (effectiveUntil - DateTimeOffset.MinValue > TimeSpan.FromDays(30) ? effectiveUntil.AddDays(-30) : DateTimeOffset.MinValue);
        if (effectiveSince > effectiveUntil)
        {
            return BadRequest(new { message = "'since' must be earlier than 'until'." });
        }

        // The report allocates one bucket per day, so the window is bounded like the rollup and export intervals.
        if (effectiveUntil - effectiveSince > TimeSpan.FromDays(MaxUsageReportDays))
        {
            return BadRequest(new { message = $"The window must be at most {MaxUsageReportDays} days." });
        }

        // auto (the default) reads rolled days from the rollups; raw reads the whole window from the raw stores (diagnostic switch).
        UsageReportSource reportSource;
        if (string.IsNullOrWhiteSpace(source) || string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase))
        {
            reportSource = UsageReportSource.Auto;
        }
        else if (string.Equals(source, "raw", StringComparison.OrdinalIgnoreCase))
        {
            reportSource = UsageReportSource.Raw;
        }
        else
        {
            return BadRequest(new { message = "'source' must be 'auto' or 'raw'." });
        }

        var report = await _usageAnalytics.GetReportAsync(
            TenantId,
            effectiveSince,
            effectiveUntil,
            cancellationToken,
            reportSource);
        return Ok(report);
    }

    /// <summary>The longest window of one per-run usage report, in days.</summary>
    public const int MaxUsageRunsDays = 31;

    /// <summary>The most rows of each store one per-run usage report reads before it says it is truncated.</summary>
    private const int MaxUsageRunsRows = 200_000;

    /// <summary>
    /// <c>GET api/admin/analytics/usage/runs</c> (policy <c>lari.usage.read</c>). The cost of the window run by run, to reconcile the usage report
    /// with the run list and with media spend: per run the model cost (ledger rows) and the media cost (generation rows), then what belongs to no
    /// run, and the runs beyond <paramref name="limit"/> added together. <c>totalCost</c> is the sum of all of them. Returns <c>400</c> when the window
    /// is inverted or longer than <see cref="MaxUsageRunsDays"/> days.
    /// </summary>
    /// <param name="since">Start of the window; 24 hours before <paramref name="until"/> when omitted.</param>
    /// <param name="until">End of the window (inclusive); now when omitted.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="ledger">The token usage ledger.</param>
    /// <param name="generation">The media generation usage store; without it media cost is zero.</param>
    /// <param name="limit">The most runs listed, the most expensive first (200 when zero or negative, at most 1000).</param>
    /// <param name="restrictions">Host rules about who sees only their own part of the company.</param>
    [Authorize(Policy = LariPermissions.UsageRead)]
    [HttpGet("analytics/usage/runs")]
    public async Task<IActionResult> GetUsageByRun(
        [FromQuery] DateTimeOffset? since,
        [FromQuery] DateTimeOffset? until,
        CancellationToken cancellationToken,
        [FromServices] IEmbeddingUsageStore ledger,
        [FromServices] IGenerationUsageStore? generation = null,
        [FromQuery] int limit = 0,
        [FromServices] IEnumerable<ICompanyViewRestriction>? restrictions = null)
    {
        if (await CompanyViewRefusalAsync(restrictions, cancellationToken) is { } refused) return refused;
        var end = until ?? DateTimeOffset.UtcNow;
        var start = since ?? (end - DateTimeOffset.MinValue > TimeSpan.FromDays(1) ? end.AddDays(-1) : DateTimeOffset.MinValue);
        if (start > end)
        {
            return BadRequest(new { message = "'since' must be earlier than 'until'." });
        }

        if (end - start > TimeSpan.FromDays(MaxUsageRunsDays))
        {
            return BadRequest(new { message = $"The window must be at most {MaxUsageRunsDays} days." });
        }

        return Ok(await UsageByRun.BuildAsync(
            ledger, generation, TenantId, start, end, limit <= 0 ? 200 : Math.Min(limit, 1000), MaxUsageRunsRows, cancellationToken));
    }

    /// <summary>
    /// <c>GET api/admin/security-audit</c> (policy <c>lari.audit.read</c>). Returns <c>200</c> with the security audit entries of the tenant,
    /// optionally of one user, newest first. <paramref name="limit"/> defaults to 50 when it is zero or negative and is capped at 500 per page; <paramref name="offset"/>
    /// skips that many entries. <c>from</c> and <c>before</c> (instants, the second excluded), <c>action</c>, <c>excludeSignIns</c>, <c>excludeViews</c> and <c>q</c> (identifier or detail, plus the event kinds in <c>textAction</c>) search the whole trail, and the total then counts the matches. The headers <c>X-Lari-Has-More</c>, <c>X-Lari-Next-Cursor</c> and <c>X-Lari-Next-Offset</c> say when more exist and where the next page starts; a client that pages sends <paramref name="cursor"/> (the opaque <c>X-Lari-Next-Cursor</c>) instead of an offset. <c>X-Lari-Total-Count</c> is how many entries match the user filter, when the store can tell.
    /// </summary>
    /// <param name="cursor">The <c>X-Lari-Next-Cursor</c> of the previous page; cannot be combined with an offset.</param>
    /// <param name="userId">Restricts the entries to this user.</param>
    /// <param name="limit">The maximum number of entries.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="offset">How many entries to skip.</param>
    /// <param name="from">Only entries at or after this instant.</param>
    /// <param name="before">Only entries before this instant.</param>
    /// <param name="action">Only this kind of event.</param>
    /// <param name="excludeSignIns">Leaves out successful sign-ins, unless <paramref name="action"/> is set.</param>
    /// <param name="q">Text to find in the identifier or the detail.</param>
    /// <param name="textAction">Event kinds whose shown name matches <paramref name="q"/>.</param>
    /// <param name="excludeViews">Leaves out the events that only record a look (run history and memory map), unless <paramref name="action"/> is set.</param>
    /// <param name="sourceIp">Only entries that came from exactly this address.</param>
    [Authorize(Policy = LariPermissions.AuditRead)]
    [HttpGet("security-audit")]
    public async Task<IActionResult> ListSecurityAudit(
        [FromQuery] string? userId,
        [FromQuery] int limit,
        CancellationToken cancellationToken,
        [FromQuery] int offset = 0,
        [FromQuery] string? cursor = null,
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? before = null,
        [FromQuery] Lari.AI.Core.Identity.Auditing.SecurityAuditAction? action = null,
        [FromQuery] bool excludeSignIns = false,
        [FromQuery] string? q = null,
        [FromQuery] Lari.AI.Core.Identity.Auditing.SecurityAuditAction[]? textAction = null,
        [FromQuery] bool excludeViews = false,
        [FromQuery] string? sourceIp = null)
    {
        if (sourceIp?.Length > 64)
        {
            return BadRequest(new { message = "The address must be at most 64 characters." });
        }

        if (q?.Length > 200)
        {
            return BadRequest(new { message = "The search text must be at most 200 characters." });
        }

        var filter = new Lari.AI.Core.Identity.Auditing.SecurityAuditFilter
        {
            UserId = userId,
            From = from?.ToUniversalTime(),
            Before = before?.ToUniversalTime(),
            Action = action,
            ExcludeSignIns = excludeSignIns,
            ExcludeViews = excludeViews,
            Text = q,
            TextActions = textAction ?? [],
            SourceIp = sourceIp
        };
        var pageSize = limit <= 0 ? 50 : Math.Min(limit, 500);
        var skip = Math.Max(0, offset);
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after = null;
        if (cursor is not null && (skip != 0 || !Lari.AI.Core.Paging.KeysetCursorToken.TryDecode(cursor, out after)))
        {
            return BadRequest(new { message = "The cursor must be the X-Lari-Next-Cursor of a previous page, and cannot be combined with an offset." });
        }

        if (skip + pageSize + 1 > MaxAuditScan)
        {
            return BadRequest(new { message = $"The offset and limit together must stay within {MaxAuditScan - 1} entries." });
        }

        // One more than the page tells whether the list goes on. A cursor reads only the page; an offset (older clients) reads and
        // drops the entries before it, which is why it is bounded.
        // The first page and every cursor page share one total order, (timestamp, id) descending, so the cursor of the first page
        // continues it without a gap or a repeat; only an offset into the list reads the old way.
        var keyset = skip == 0;
        var read = filter.NarrowsEvents
            ? await _securityAudit.SearchPageAsync(TenantId, filter, after, skip + pageSize + 1, cancellationToken)
            : keyset
                ? await _securityAudit.ListPageAsync(TenantId, userId, after, pageSize + 1, cancellationToken)
                : await _securityAudit.ListAsync(TenantId, userId, skip + pageSize + 1, cancellationToken);
        var counted = filter.NarrowsEvents
            ? await _securityAudit.CountMatchingAsync(TenantId, filter, cancellationToken)
            : await _securityAudit.CountAsync(TenantId, userId, cancellationToken);
        if (counted is { } total)
        {
            Response.Headers["X-Lari-Total-Count"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var page = keyset ? read.Take(pageSize).ToArray() : read.Skip(skip).Take(pageSize).ToArray();
        var hasMore = keyset ? read.Count > pageSize : read.Count > skip + pageSize;
        Response.Headers["X-Lari-Has-More"] = hasMore ? "true" : "false";
        if (hasMore)
        {
            var last = page[^1];
            Response.Headers["X-Lari-Next-Cursor"] = Lari.AI.Core.Paging.KeysetCursorToken.Encode(last.Timestamp, last.Id);
            if (cursor is null)
            {
                Response.Headers["X-Lari-Next-Offset"] = (skip + pageSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return Ok(page);
    }

    /// <summary>
    /// The most audit entries one request reads to build a page (offset plus page size). The stores have no offset, so a deep page reads and
    /// drops everything before it; the bound keeps one request from loading tens of thousands of entries.
    /// </summary>
    private const int MaxAuditScan = 5_000;

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private async ValueTask<IReadOnlyList<UserAccessProfile>> ListProfilesForTenantAsync(
        CancellationToken cancellationToken)
    {
        var profiles = await _users.ListProfilesAsync(
            TenantId,
            cancellationToken);
        return await _access.DescribeUsersAsync(TenantId, profiles, cancellationToken);
    }

    private static IReadOnlyList<string> NormalizeProfileIds(IReadOnlyList<string>? ids)
        => (ids ?? [])
            .Select(AccessProfileRules.NormalizeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// The memory policy as the API returns it. <c>graphExtraction</c> is the tenant choice for the memory graph extraction; an
    /// agent-scoped answer has none (<c>null</c>), because the extraction is chosen for the whole tenant.
    /// </summary>
    private static object ToMemoryPolicyResponse(MemoryGovernancePolicy policy, bool tenantScope = false, object? embedding = null)
        => new
        {
            policy.TenantId,
            AgentId = policy.AgentId?.Value,
            policy.IsEnabled,
            Scope = policy.Scope.ToString(),
            RetentionDays = policy.RetentionPeriod.HasValue
                ? (int?)policy.RetentionPeriod.Value.TotalDays
                : null,
            // A default that nobody saved has no date: a fresh timestamp on every read would look like the rule changes by itself.
            UpdatedAt = policy.UpdatedBy == "system" ? (DateTimeOffset?)null : policy.UpdatedAt,
            UpdatedBy = policy.UpdatedBy == "system" ? null : policy.UpdatedBy,
            GraphExtraction = tenantScope ? DescribeGraphPolicy(policy.GraphExtraction) : null,
            Embedding = tenantScope ? embedding ?? DescribePolicy(policy.Embedding) : null
        };

    private static object DescribePolicy(MemoryEmbeddingPolicy? embedding)
        => new { embedding?.Module, embedding?.Model, embedding?.Dimensions };

    private static object? DescribeProfile(MemoryEmbeddingProfile? profile)
        => profile is null ? null : new { profile.Module, profile.Model, profile.Dimensions, profile.Generation, Description = profile.Describe() };

    /// <summary>
    /// The embedding section of the tenant policy: the stored choices, <c>effective</c> (what the vector tier uses now and where it comes from:
    /// <c>active</c> when a profile is recorded, else <c>policy</c> or <c>host</c>), <c>pending</c> (the profile the policy asks for when it
    /// differs from the recorded one and needs a re-embedding) and <c>hostDefaultChanged</c>.
    /// </summary>
    private async Task<object?> DescribeEmbeddingAsync(MemoryGovernancePolicy policy, bool tenantScope, CancellationToken cancellationToken)
    {
        if (!tenantScope || _embeddingGuard is null)
        {
            return null;
        }

        var view = await _embeddingGuard.DescribeAsync(TenantId, cancellationToken);
        return new
        {
            view.Policy.Module,
            view.Policy.Model,
            view.Policy.Dimensions,
            Effective = new
            {
                view.Effective.Module,
                view.Effective.Model,
                view.Effective.Dimensions,
                view.Effective.Generation,
                view.Source
            },
            Pending = DescribeProfile(view.Pending),
            HostDefault = new { view.HostDefault.Module, view.HostDefault.Dimensions },
            view.HostDefaultChanged,
            view.HasVectorData
        };
    }

    private static object DescribeGraphPolicy(MemoryGraphExtractionPolicy? graph)
    {
        graph ??= MemoryGraphExtractionPolicy.Inherit;
        return new
        {
            Enabled = graph.Enabled.ToString().ToLowerInvariant(),
            graph.Provider,
            graph.Model,
            graph.VerificationProvider,
            graph.VerificationModel,
            VerificationMode = graph.VerificationMode?.ToString(),
            graph.MinConfidence
        };
    }

    /// <summary>
    /// The ranking policy of a scope with what the search would really use. <c>Effective</c> is resolved like the search resolves it: the
    /// memory policy template bound to the agent wins, then the agent row, then the tenant row, then the defaults (<c>source</c> says which:
    /// <c>template</c>, <c>agent</c>, <c>tenant</c> or <c>default</c>). <c>GraphRecall</c>, <c>RerankClients</c> and <c>Strategies</c> are the
    /// facts of this host that the screen needs to warn honestly: a strategy that degrades, a graph recall that is off, the chat clients a
    /// reranker can be chosen from.
    /// </summary>
    private async Task<object> ToMemoryRankingPolicyResponseAsync(
        MemoryRankingPolicy policy, AgentId? scopedAgentId, CancellationToken cancellationToken)
    {
        var config = policy.ToConfig();
        string source;
        Guid? templateId = null;
        if (scopedAgentId is not null
            && await _agents.GetAsync(scopedAgentId, TenantId, cancellationToken: cancellationToken) is { MemoryPolicyId: { } boundTemplate }
            && await _memoryPolicyTemplates.GetAsync(boundTemplate, TenantId, cancellationToken) is { } template)
        {
            config = template.Config;
            templateId = template.Id;
            source = "template";
        }
        else
        {
            source = policy.AgentId is not null ? "agent" : policy.UpdatedBy == "system" ? "default" : "tenant";
        }

        var graphRecallEnabled = _memoryGraphRecall is { Enabled: true };
        var resolution = MemoryRankingResolution.Resolve(config.Strategy, _memoryRankers, graphRecallEnabled);
        var rerankClients = _chatClients.GetRegisteredClientNames().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var finalTopK = Math.Clamp(config.FinalTopK, 1, MemoryRetrievalLimits.MaxFinalTopK);
        var tierWeightDefaults = config.Strategy == MemoryRankingStrategyKind.ReciprocalRankFusion
            ? MemoryRetrievalLimits.TierWeightKeys.ToDictionary(key => key, _ => 1.0)
            : MemoryRetrievalLimits.DefaultWeightedFusionWeights.ToDictionary(pair => pair.Key, pair => pair.Value);

        return new
        {
            policy.TenantId,
            AgentId = policy.AgentId?.Value,
            Strategy = policy.Strategy.ToString(),
            policy.TopKPerBackend,
            policy.FinalTopK,
            policy.MinScore,
            policy.RecencyHalfLifeHours,
            policy.ImportanceWeight,
            policy.EnableCrossEncoderRerank,
            policy.RerankModelId,
            policy.AutoInjectIntoContext,
            policy.AutoInjectTokenBudget,
            policy.TierWeights,
            policy.RrfK,
            policy.RerankCandidates,
            policy.AutoInjectUsePreviousMessage,
            policy.AutoInjectMinScore,
            Effective = new
            {
                Source = source,
                TemplateId = templateId,
                Strategy = config.Strategy.ToString(),
                ResolvedStrategy = resolution.Resolved.ToString(),
                StrategyDegradedReason = resolution.DegradedReason,
                TopKPerBackend = Math.Clamp(config.TopKPerBackend, 1, MemoryRetrievalLimits.MaxTopKPerBackend),
                FinalTopK = finalTopK,
                config.MinScore,
                config.RecencyHalfLifeHours,
                config.ImportanceWeight,
                config.EnableCrossEncoderRerank,
                config.RerankModelId,
                RerankModelRegistered = config.RerankModelId is null
                    || rerankClients.Contains(config.RerankModelId, StringComparer.OrdinalIgnoreCase),
                config.AutoInjectIntoContext,
                config.AutoInjectUsePreviousMessage,
                config.AutoInjectMinScore,
                AutoInjectTokenBudget = config.AutoInjectTokenBudget ?? MemoryRetrievalLimits.DefaultAutoInjectTokenBudget,
                RrfK = config.RrfK ?? MemoryRetrievalLimits.DefaultRrfK,
                RerankCandidates = Math.Clamp(
                    Math.Max(config.RerankCandidates ?? MemoryRetrievalLimits.DefaultRerankCandidates, finalTopK),
                    1,
                    MemoryRetrievalLimits.MaxRerankCandidates),
                TierWeights = tierWeightDefaults
                    .ToDictionary(pair => pair.Key, pair => config.TierWeights is { } own && own.TryGetValue(pair.Key, out var value) ? value : pair.Value)
            },
            GraphRecall = new { Enabled = graphRecallEnabled },
            RerankClients = rerankClients,
            Strategies = Enum.GetValues<MemoryRankingStrategyKind>()
                .Select(strategy =>
                {
                    var resolved = MemoryRankingResolution.Resolve(strategy, _memoryRankers, graphRecallEnabled);
                    return new
                    {
                        Name = strategy.ToString(),
                        Registered = _memoryRankers.Count == 0
                            ? strategy == MemoryRankingStrategyKind.ScoreMerge
                            : _memoryRankers.Any(ranker => ranker.Strategy == strategy),
                        Runs = resolved.Resolved.ToString(),
                        resolved.DegradedReason
                    };
                })
                .ToArray(),
            Limits = new
            {
                MaxTopKPerBackend = MemoryRetrievalLimits.MaxTopKPerBackend,
                MaxFinalTopK = MemoryRetrievalLimits.MaxFinalTopK,
                MaxRerankCandidates = MemoryRetrievalLimits.MaxRerankCandidates,
                MaxAutoInjectTokenBudget = MemoryRetrievalLimits.MaxAutoInjectTokenBudget,
                MinRrfK = MemoryRetrievalLimits.MinRrfK,
                MaxRrfK = MemoryRetrievalLimits.MaxRrfK
            },
            policy.UpdatedAt,
            policy.UpdatedBy
        };
    }

    private async Task<object> ToSettingsResponseAsync(LariSystemSettings settings, CancellationToken cancellationToken)
    {
        var resolvedAgent = settings.DefaultAgentId.HasValue
            ? await _agents.GetAsync(new AgentId(settings.DefaultAgentId.Value), TenantId, cancellationToken: cancellationToken)
            : null;
        return new
        {
            settings.TenantId,
            settings.SelfRegistrationEnabled,
            settings.PasswordRegistrationEnabled,
            settings.GoogleAuthenticationEnabled,
            settings.GitHubAuthenticationEnabled,
            settings.DefaultProfileIds,
            defaultAgentId = settings.DefaultAgentId,
            defaultAgentName = resolvedAgent?.Name,
            defaultAgentDisplayName = resolvedAgent?.Name,
            contextSettings = settings.DefaultAgentContext,
            presentation = TenantPresentationResponses.ToResponse(settings.Presentation),
            settings.UpdatedAt,
            googleConfigured =
                LariExternalAuthentication.IsConfigured(_configuration, "Google"),
            gitHubConfigured =
                LariExternalAuthentication.IsConfigured(_configuration, "GitHub")
        };
    }

    private async ValueTask<IReadOnlyList<ToolDescriptor>?> ResolveToolsAsync(
        IReadOnlyList<string>? names,
        CancellationToken cancellationToken)
    {
        if (names is null || names.Count == 0)
        {
            return [];
        }

        var allowed = await ListToolsForTenantAsync(cancellationToken);
        var requested = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tools = allowed
            .Where(tool => requested.Contains(tool.Name))
            .ToArray();
        return tools.Length == names.Distinct(StringComparer.OrdinalIgnoreCase).Count()
            ? tools
            : null;
    }

    private async ValueTask<(IReadOnlyList<AgentHookDefinition>? Hooks, IActionResult? Error)> ResolveHooksAsync(
        IReadOnlyList<SaveAgentHookRequest>? requests,
        CancellationToken cancellationToken)
    {
        if (requests is null || requests.Count == 0)
        {
            return (null, null);
        }

        var tools = await ListToolsForTenantAsync(cancellationToken);
        var result = AgentHookAuthoring.Validate(requests, tools, _hookCommands, _hookAuthoring, TenantId);
        if (result.IsValid)
        {
            return (result.Hooks, null);
        }

        return (null, result.Forbidden
            ? StatusCode(StatusCodes.Status403Forbidden, new { message = result.Error })
            : BadRequest(new { message = result.Error }));
    }

    /// <summary>
    /// Whether command hooks can be authored for this tenant and which command ids exist. Ids only: command text is
    /// never returned.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("hook-commands")]
    public IActionResult ListHookCommands()
    {
        var allowed = _hookCommands is not null && _hookAuthoring.AllowsCommandHooks(TenantId);
        object[] commands = allowed
            ? _hookCommands!.CommandIds.OrderBy(id => id, StringComparer.Ordinal).Select(id => (object)new { id }).ToArray()
            : [];
        return Ok(new { allowed, commands });
    }

    private async ValueTask<IReadOnlyList<ToolDescriptor>> ListToolsForTenantAsync(
        CancellationToken cancellationToken)
    {
        // Only this tenant's tools are read. Hiding a native tool because another tenant uses the same name would
        // need a cross-tenant view of tool names, which this endpoint does not have.
        var all = await _tools.ListAsync(
            ToolQuery.All,
            TenantId,
            cancellationToken);
        return all.ToArray();
    }

    private async ValueTask<string?> ValidateBudgetAsync(
        SaveBudgetRequest request,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.LimitType))
        {
            return "The budget limit type is not valid.";
        }

        if (!Enum.IsDefined(request.Period))
        {
            return "The budget period is not valid.";
        }

        var hasPerRequestTokenLimit = request.LimitType == BudgetLimitType.Tokens
            && (request.MaxTokensPerConversation is not null || request.MaxTokensPerEmbedding is not null);
        if (request.Limit < 0 || (request.Limit == 0 && !hasPerRequestTokenLimit))
        {
            return "The budget limit must be greater than zero.";
        }

        if (request.AlertThreshold is <= 0 or > 1)
        {
            return "The alert must be greater than zero and less than or equal to 100%.";
        }

        if (request.LimitType == BudgetLimitType.Currency
            && string.IsNullOrWhiteSpace(request.Currency))
        {
            return "Currency is required for currency-based budgets.";
        }

        if (request.LimitType == BudgetLimitType.Currency
            && BudgetCurrencyPolicy.Validate(request.Currency) is { } currencyError)
        {
            return currencyError;
        }

        if (request.LimitType == BudgetLimitType.Tokens
            && request.MaxTokensPerConversation is null
            && request.MaxTokensPerEmbedding is null
            && request.MaxTokensTotal is null)
        {
            return "Token budgets require at least one limit (per-conversation, per-embedding, or total).";
        }

        if (request.MaxTokensPerConversation is <= 0
            || request.MaxTokensPerEmbedding is <= 0
            || request.MaxTokensTotal is <= 0)
        {
            return "Token limits must be positive when provided.";
        }

        var userId = NormalizeUserId(request.UserId);
        if (userId is not null
            && await _users.GetByIdAsync(TenantId, userId, cancellationToken) is null)
        {
            return "The selected user does not belong to this tenant.";
        }

        var agentId = NormalizeOptional(request.AgentId);
        if (agentId is not null)
        {
            if (!Guid.TryParse(agentId, out var agentGuid))
            {
                return "The selected agent does not belong to this tenant.";
            }

            var agent = await _agents.GetAsync(new AgentId(agentGuid), TenantId, cancellationToken: cancellationToken);
            if (agent is null
                || !agent.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase))
            {
                return "The selected agent does not belong to this tenant.";
            }
        }

        return null;
    }

    private LariBudget ToBudget(Guid id, SaveBudgetRequest request)
        => new(
            id,
            TenantId,
            NormalizeUserId(request.UserId),
            request.LimitType,
            request.Limit,
            request.Period,
            request.AlertThreshold,
            request.IsActive,
            request.LimitType == BudgetLimitType.Currency
                ? request.Currency.Trim().ToUpperInvariant()
                : "TOKENS",
            AgentId: NormalizeOptional(request.AgentId),
            MaxTokensPerConversation: request.MaxTokensPerConversation,
            MaxTokensPerEmbedding: request.MaxTokensPerEmbedding,
            MaxTokensTotal: request.MaxTokensTotal,
            IsUnlimited: request.LimitType == BudgetLimitType.Tokens
                && request.Limit == 0
                && request.MaxTokensTotal is null);

    private static string? NormalizeUserId(string? userId)
        => NormalizeOptional(userId);

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeExecutionKind(string? requested, string fallback)
        => string.IsNullOrWhiteSpace(requested) ? fallback : requested.Trim().ToLowerInvariant();

    /// <summary>
    /// Validates the agent's provider settings against the chosen provider module with the same rules the run time applies:
    /// only agent-overridable, non-secret, non-endpoint parameters, typed values, nothing the host pins and nothing above an
    /// operator limit. Returns the normalised options (null when none are set).
    /// </summary>
    private async ValueTask<(IReadOnlyDictionary<string, string>? Options, string? Error)> ResolveProviderOptionsAsync(
        SaveAgentRequest request,
        bool isLari,
        CancellationToken cancellationToken)
    {
        if (request.ProviderOptions is not { Count: > 0 } requested)
        {
            return (null, null);
        }

        if (!isLari)
        {
            return (null, "Provider settings apply to the native model loop only; CLI agents configure their provider on the profile.");
        }

        var module = FindModelProvider(request.ChatClientName);
        if (module is null)
        {
            return (null, "Provider settings need a provider: choose one first.");
        }

        var effective = await ResolveProviderValuesAsync(module, cancellationToken);
        var limits = await ResolveOperatorLimitsAsync(module, effective, cancellationToken);
        var evaluation = AgentProviderOptions.Evaluate(
            module,
            requested,
            parameter => ModuleParameterResolver.IsHostPinned(module.Name, parameter, _configuration),
            limits,
            AgentProviderCeilingBehavior.Reject);
        if (!evaluation.IsClean)
        {
            return (null, string.Join(" ", evaluation.Issues.Select(issue => issue.Message)));
        }

        return (evaluation.Applied.Count == 0 ? null : new Dictionary<string, string>(evaluation.Applied), null);
    }

    /// <summary>
    /// The provider's effective module values for this tenant (host configuration over tenant configuration over the declared
    /// default). Never returned to a client as is: callers pick non-secret values only. A value that cannot be read (a stored
    /// secret that does not decrypt) yields an empty set rather than failing the request.
    /// </summary>
    private async ValueTask<IReadOnlyDictionary<string, string>> ResolveProviderValuesAsync(
        ModuleDescriptor module,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ModuleParameterResolver.ResolveAsync(
                module,
                TenantId,
                module.Name,
                HttpContext.RequestServices.GetService<IModuleConfigStore>(),
                _configuration,
                HttpContext.RequestServices.GetService<ISecretEncryptionService>(),
                cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return new Dictionary<string, string>();
        }
    }

    private ValueTask<IReadOnlyDictionary<string, string>> ResolveOperatorLimitsAsync(
        ModuleDescriptor module,
        IReadOnlyDictionary<string, string> effective,
        CancellationToken cancellationToken)
        => ModuleParameterResolver.ResolveOperatorLimitsAsync(
            module,
            TenantId,
            module.Name,
            HttpContext.RequestServices.GetService<IModuleConfigStore>(),
            _configuration,
            effective,
            cancellationToken);

    /// <summary>
    /// The settings an agent may override for a provider (<c>AgentOverridable</c> module parameters), each with the provider's
    /// effective value for this tenant as its default. Secrets, endpoints and read-only parameters are never listed, and the
    /// value of a host-pinned parameter is shown as locked. The model list of a field that names the model catalog comes
    /// from <c>GET api/admin/modules/{name}/model-options</c>.
    /// </summary>
    [Authorize(Policy = LariPermissions.AgentsManage)]
    [HttpGet("agent-providers/{name}/options")]
    public async Task<IActionResult> ListAgentProviderOptions(string name, CancellationToken cancellationToken)
    {
        var module = FindModelProvider(name);
        if (module is null)
        {
            // Not an error: a provider this host does not wire simply has nothing to configure per agent.
            return Ok(new { provider = name, available = false, options = Array.Empty<object>() });
        }

        var effective = await ResolveProviderValuesAsync(module, cancellationToken);
        var limits = await ResolveOperatorLimitsAsync(module, effective, cancellationToken);
        return Ok(new
        {
            provider = module.Name,
            available = true,
            options = AgentProviderOptions.Overridable(module).Select(parameter =>
            {
                var pinned = ModuleParameterResolver.IsHostPinned(module.Name, parameter.Name, _configuration);
                effective.TryGetValue(parameter.Name, out var providerValue);
                return new
                {
                    name = parameter.Name,
                    displayName = parameter.DisplayName,
                    description = parameter.Description,
                    type = ModuleParameterTypes.Resolve(parameter).ToString().ToLowerInvariant(),
                    allowedValues = parameter.AllowedValues?.Select(option => new { value = option.Value, label = option.Label ?? option.Value }),
                    min = parameter.Min,
                    max = parameter.Max,
                    unit = parameter.Unit,
                    optionsSource = parameter.OptionsSource,
                    allowCustomValue = parameter.AllowCustomValue,
                    validationPattern = parameter.ValidationPattern,
                    formatHint = parameter.FormatHint,
                    // The agent may lower the operator's value, never raise it. `limit` is that value when an operator set one
                    // (host configuration or a tenant value); the declared default is not a limit.
                    isCeiling = parameter.AgentOverrideCeiling,
                    limit = limits.TryGetValue(parameter.Name, out var limitValue) ? limitValue : null,
                    // Fixed by host configuration: shown, but not editable per agent.
                    isHostPinned = pinned,
                    // The provider's effective value for this tenant (null when unset). Overridable parameters are never secret.
                    providerValue = string.IsNullOrEmpty(providerValue) ? null : providerValue
                };
            })
        });
    }

    private static AgentOutcome ToOutcome(SaveAgentOutcomeRequest request) => new(
        (request.Criteria ?? [])
            .Select(criterion => new OutcomeCriterion(criterion?.Name?.Trim() ?? string.Empty, criterion?.Description?.Trim() ?? string.Empty))
            .ToArray(),
        request.MaxAttempts,
        request.PassScore,
        request.MinCriterionScore,
        string.IsNullOrWhiteSpace(request.ChatClientName) ? null : request.ChatClientName.Trim(),
        string.IsNullOrWhiteSpace(request.ModelId) ? null : request.ModelId.Trim(),
        request.MaxCostUsd);

    /// <summary>
    /// The ceilings and references of a save request. Only values the request changes are checked, so an agent stored before a
    /// ceiling existed, or with a model its provider stopped listing, can still be edited.
    /// </summary>
    private async ValueTask<string?> ValidateAgentCeilingsAsync(
        SaveAgentRequest request,
        string executionKind,
        AgentDefinition? existing,
        CancellationToken cancellationToken)
    {
        var name = request.Name.Trim();
        if (name.Length > AgentInputLimits.MaxNameLength && name != existing?.Name)
        {
            return $"The name must have at most {AgentInputLimits.MaxNameLength} characters.";
        }

        var description = request.Description.Trim();
        if (description.Length > AgentInputLimits.MaxDescriptionLength && description != existing?.Description)
        {
            return $"The description must have at most {AgentInputLimits.MaxDescriptionLength} characters.";
        }

        var prompt = request.SystemPrompt?.Trim() ?? string.Empty;
        var maxPromptLength = await MaxSystemPromptLengthAsync(cancellationToken);
        if (prompt.Length > maxPromptLength && prompt != existing?.SystemPrompt)
        {
            return $"The system prompt must have at most {maxPromptLength} characters.";
        }

        if (request.MaxToolSeconds is < 1 or > Lari.AI.Core.Identity.Configuration.TenantRunLimits.MaxToolSecondsCeiling
            && request.MaxToolSeconds != existing?.MaxToolSeconds)
        {
            return $"The time of a tool call must be between 1 and {Lari.AI.Core.Identity.Configuration.TenantRunLimits.MaxToolSecondsCeiling} seconds.";
        }

        if (request.DisabledChannels?.Any(channel => !AgentChannels.All.Contains(channel?.Trim(), StringComparer.OrdinalIgnoreCase)) == true)
        {
            return $"The channels must be among: {string.Join(", ", AgentChannels.All)}.";
        }

        if (NormalizeOptional(request.ReplyLanguage) is { } replyLanguage && !AgentReplyLanguages.All.Contains(replyLanguage))
        {
            return $"The reply language must be one of: {string.Join(", ", AgentReplyLanguages.All)}.";
        }

        if (request.ToolLimits is { } toolLimits && Lari.AI.Core.Agents.Domain.AgentToolLimit.Validate(toolLimits) is { } toolLimitProblem)
        {
            return toolLimitProblem;
        }

        if (request.MaxOutputTokens > AgentInputLimits.MaxOutputTokens && request.MaxOutputTokens != existing?.MaxOutputTokens)
        {
            return $"The token limit must be at most {AgentInputLimits.MaxOutputTokens}.";
        }

        if (request.MaxToolCalls is < 1 or > AgentInputLimits.MaxToolCalls && request.MaxToolCalls != existing?.MaxToolCalls)
        {
            return $"The tool call limit must be between 1 and {AgentInputLimits.MaxToolCalls}.";
        }

        var limitProblem = Lari.AI.Core.Identity.Configuration.TenantRunLimits.Validate(
            maxToolCalls: null,
            request.MaxRunSeconds == existing?.MaxRunSeconds ? null : request.MaxRunSeconds,
            request.MaxRunCostUsd == existing?.MaxRunCostUsd ? null : request.MaxRunCostUsd,
            request.MaxDelegationDepth == existing?.MaxDelegationDepth ? null : request.MaxDelegationDepth);
        if (limitProblem is not null)
        {
            return limitProblem;
        }

        if ((await _settings.GetAsync(TenantId, cancellationToken))?.RunLimits is { } organization)
        {
            var above = organization.RefuseAbove(
                    request.MaxToolCalls == existing?.MaxToolCalls ? null : request.MaxToolCalls,
                    request.MaxRunSeconds == existing?.MaxRunSeconds ? null : request.MaxRunSeconds,
                    request.MaxRunCostUsd == existing?.MaxRunCostUsd ? null : request.MaxRunCostUsd,
                    request.MaxDelegationDepth == existing?.MaxDelegationDepth ? null : request.MaxDelegationDepth,
                    request.MaxToolSeconds == existing?.MaxToolSeconds ? null : request.MaxToolSeconds)
                ?? (request.ToolLimits ?? [])
                    .Where(limit => existing?.ToolLimits?.Contains(limit) != true)
                    .Select(organization.RefuseAbove)
                    .FirstOrDefault(problem => problem is not null);
            if (above is not null)
            {
                return above;
            }
        }

        var newRoles = Normalize(request.RequiredRoles, [])
            .Except(existing?.RequiredRoles ?? [], StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (newRoles.Length > 0 && !await RolesExistAsync(newRoles, cancellationToken))
        {
            return "One or more roles do not exist.";
        }

        var newProfiles = Normalize(request.RequiredProfiles, [])
            .Except(existing?.RequiredProfiles ?? [], StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (newProfiles.Length > 0)
        {
            var known = (await _access.ListAsync(TenantId, cancellationToken))
                .Select(view => view.Profile.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!newProfiles.All(known.Contains))
            {
                return "One or more access profiles do not exist.";
            }
        }

        var model = request.ModelId?.Trim() ?? string.Empty;
        if (executionKind == AgentExecutionKinds.Lari
            && model.Length > 0
            && FindModelProvider(request.ChatClientName)?.Name is { } provider
            && !(existing is not null
                && string.Equals(existing.ModelId, model, StringComparison.Ordinal)
                && string.Equals(existing.ChatClientName, provider, StringComparison.OrdinalIgnoreCase))
            && await ListProviderModelIdsAsync(provider, cancellationToken) is { } catalog
            && !catalog.Contains(model))
        {
            return $"Model '{model}' is not in the catalog of provider '{provider}'.";
        }

        return null;
    }

    /// <summary>
    /// A role exists when it is built in, is the name of an access profile, is one the caller holds, or is already required by an
    /// agent of the tenant (a module's own role).
    /// </summary>
    private async ValueTask<bool> RolesExistAsync(IReadOnlyList<string> roles, CancellationToken cancellationToken)
    {
        var known = new HashSet<string>(
            [LariRoles.Administrator, LariRoles.Developer, LariRoles.Operator, LariRoles.Viewer],
            StringComparer.OrdinalIgnoreCase);
        known.UnionWith(User.FindAll(ClaimTypes.Role).Select(claim => claim.Value));
        if (roles.All(known.Contains))
        {
            return true;
        }

        known.UnionWith((await _access.ListAsync(TenantId, cancellationToken)).Select(view => view.Profile.Name));
        known.UnionWith((await _agents.ListAsync(TenantId, cancellationToken)).SelectMany(agent => agent.RequiredRoles));
        return roles.All(known.Contains);
    }

    private async ValueTask<string?> ValidateAgentAsync(
        SaveAgentRequest request,
        string executionKind,
        CancellationToken cancellationToken,
        bool allowAutomaticProvider = false)
    {
        if (string.IsNullOrWhiteSpace(request.Name)
            || string.IsNullOrWhiteSpace(request.Description))
        {
            return "Name and description are required.";
        }

        if (request.TaskBudgetTokens < AgentDefinition.MinTaskBudgetTokens)
        {
            return $"A task budget must be at least {AgentDefinition.MinTaskBudgetTokens} tokens.";
        }

        if (request.Outcome is not null && ToOutcome(request.Outcome).Validate() is { } outcomeProblem)
        {
            return outcomeProblem;
        }

        if (!string.IsNullOrWhiteSpace(request.ToolExposureMode)
            && !(string.Equals(request.ToolExposureMode, nameof(ToolExposureMode.Deferred), StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.ToolExposureMode, nameof(ToolExposureMode.PermittedOnly), StringComparison.OrdinalIgnoreCase)))
        {
            return "toolExposureMode must be 'Deferred' or 'PermittedOnly'.";
        }

        // The DefaultAgent may stay automatic (no provider): the provider is resolved per tenant at run time. A pinned
        // provider still has to be enabled; its model may stay empty (the provider's default).
        var automatic = allowAutomaticProvider
            && executionKind == AgentExecutionKinds.Lari
            && string.IsNullOrWhiteSpace(request.ChatClientName);
        if (executionKind == AgentExecutionKinds.Lari && automatic)
        {
            // Nothing to validate: no provider is pinned.
        }
        else if (executionKind == AgentExecutionKinds.Lari)
        {
            if (string.IsNullOrWhiteSpace(request.ChatClientName))
            {
                return "Select a configured provider.";
            }

            var providerModule = FindModelProvider(request.ChatClientName);
            if (providerModule is null)
            {
                return "Select a configured provider.";
            }
            var enablement = await _moduleEnablement.GetAsync(
                TenantId, providerModule.Name, cancellationToken);
            if (!enablement.IsEnabled)
            {
                return "This provider is not enabled for your tenant.";
            }
        }
        else
        {
            var cliError = ValidateCliSelection(request, executionKind);
            if (cliError is not null) return cliError;
        }

        if (string.IsNullOrWhiteSpace(request.ModelId) && !allowAutomaticProvider)
        {
            return "Select or enter a model.";
        }

        if (request.Temperature is < 0 or > 2)
        {
            return "Temperature must be between 0 and 2.";
        }

        if (request.TopP is <= 0 or > 1)
        {
            return "Top P must be greater than 0 and less than or equal to 1.";
        }

        if (request.TopK is <= 0)
        {
            return "Top K must be greater than zero.";
        }

        if (request.MaxOutputTokens is <= 0)
        {
            return "The token limit must be greater than zero.";
        }

        if (request.MaxIterations is < 1 or > MaxAgentIterations)
        {
            return $"The iteration limit must be between 1 and {MaxAgentIterations}.";
        }

        if (!TryValidateEnum<ReasoningEffort>(request.ReasoningEffort, "reasoningEffort", out var effortError))
        {
            return effortError;
        }

        if (!TryValidateEnum<ReasoningOutput>(request.ReasoningOutput, "reasoningOutput", out var outputError))
        {
            return outputError;
        }

        if (!TryValidateEnum<AgentTimeContext>(request.TimeContext, "timeContext", out var timeError))
        {
            return timeError;
        }

        if (executionKind != AgentExecutionKinds.Lari
            && (!string.IsNullOrWhiteSpace(request.ReasoningEffort) || !string.IsNullOrWhiteSpace(request.ReasoningOutput)))
        {
            return "Reasoning effort and reasoning output apply to the native model loop only; CLI agents configure reasoning on their profile.";
        }

        if (!TryValidateEnum<AgentDelegationMode>(request.DelegationMode, "delegationMode", out var delegationError))
        {
            return delegationError;
        }

        if (ParseOptionalEnum<AgentDelegationMode>(request.DelegationMode) is { } requestedMode
            && request.AutoDelegateToAllAgents is { } requestedAuto
            && requestedAuto != (requestedMode == AgentDelegationMode.AllVisibleAgents))
        {
            return "autoDelegateToAllAgents conflicts with delegationMode; send delegationMode alone (AllVisibleAgents is the same as autoDelegateToAllAgents true).";
        }

        if (request.ResponseSchema is not null)
        {
            if (executionKind != AgentExecutionKinds.Lari)
            {
                return "A response schema applies to the native model loop only; CLI agents take an output schema on their profile.";
            }

            if (ToResponseSchema(request.ResponseSchema).Validate() is { } schemaProblem)
            {
                return schemaProblem;
            }
        }

        return null;
    }

    /// <summary>The most reserve models one agent may list.</summary>
    internal const int MaxFallbackModels = 3;

    /// <summary>
    /// Validates and normalizes the reserve models of a save request. <c>Models</c> is <see langword="null"/> when the request did not
    /// send the member. A reserve model needs a model id; its provider (the agent's own when blank) must be an enabled model provider
    /// of the tenant; the model must be in that provider's catalog when the catalog can be listed; and it may not repeat the main
    /// model or another reserve model.
    /// </summary>
    private async ValueTask<(IReadOnlyList<AgentFallbackModel>? Models, string? Error)> ResolveFallbackModelsAsync(
        SaveAgentRequest request,
        bool isLari,
        CancellationToken cancellationToken)
    {
        if (request.FallbackModels is null)
        {
            return (null, null);
        }

        if (request.FallbackModels.Count == 0)
        {
            return ([], null);
        }

        if (!isLari)
        {
            return (null, "Reserve models apply to the native model loop only.");
        }

        if (request.FallbackModels.Count > MaxFallbackModels)
        {
            return (null, $"At most {MaxFallbackModels} reserve models may be listed.");
        }

        var primaryProvider = FindModelProvider(request.ChatClientName)?.Name ?? string.Empty;
        var primaryModel = request.ModelId?.Trim() ?? string.Empty;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (primaryModel.Length > 0)
        {
            seen.Add($"{primaryProvider}\n{primaryModel}");
        }

        var catalogs = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.OrdinalIgnoreCase);
        var result = new List<AgentFallbackModel>(request.FallbackModels.Count);
        foreach (var item in request.FallbackModels)
        {
            var modelId = item?.ModelId?.Trim();
            if (string.IsNullOrEmpty(modelId))
            {
                return (null, "Each reserve model needs a model id.");
            }

            var provider = primaryProvider;
            if (!string.IsNullOrWhiteSpace(item!.ChatClientName))
            {
                var module = FindModelProvider(item.ChatClientName);
                if (module is null)
                {
                    return (null, $"The provider of reserve model '{modelId}' is not a configured model provider.");
                }

                provider = module.Name;
            }

            if (provider.Length > 0)
            {
                var enablement = await _moduleEnablement.GetAsync(TenantId, provider, cancellationToken);
                if (!enablement.IsEnabled)
                {
                    return (null, $"The provider of reserve model '{modelId}' is not enabled for your tenant.");
                }

                if (!catalogs.TryGetValue(provider, out var catalog))
                {
                    catalog = await ListProviderModelIdsAsync(provider, cancellationToken);
                    catalogs[provider] = catalog;
                }

                if (catalog is { Count: > 0 } && !catalog.Contains(modelId))
                {
                    return (null, $"Reserve model '{modelId}' is not in the catalog of provider '{provider}'.");
                }
            }

            if (!seen.Add($"{provider}\n{modelId}"))
            {
                return (null, $"Reserve model '{modelId}' repeats the main model or another reserve model.");
            }

            result.Add(new AgentFallbackModel(modelId, string.IsNullOrWhiteSpace(item.ChatClientName) ? string.Empty : provider));
        }

        return (result, null);
    }

    /// <summary>
    /// The other models a save request names, checked like the reserve models: the rubric judge (<c>outcome.chatClientName</c> and
    /// <c>outcome.modelId</c>) and <c>selfDelegationModels</c>. A provider must be an enabled model provider of the tenant, and a model
    /// must be in its catalog when the catalog can be listed.
    /// </summary>
    private async ValueTask<string?> ValidateAuxiliaryModelsAsync(SaveAgentRequest request, bool isLari, CancellationToken cancellationToken)
    {
        if (!isLari)
        {
            return null;
        }

        var primaryProvider = FindModelProvider(request.ChatClientName)?.Name ?? string.Empty;
        var references = new List<(string What, string Provider, string? Model)>();
        if (request.Outcome is { } outcome)
        {
            var provider = primaryProvider;
            if (!string.IsNullOrWhiteSpace(outcome.ChatClientName))
            {
                if (FindModelProvider(outcome.ChatClientName) is not { } module)
                {
                    return "The provider of the review model is not a configured model provider.";
                }

                provider = module.Name;
            }

            if (!string.IsNullOrWhiteSpace(outcome.ChatClientName) || !string.IsNullOrWhiteSpace(outcome.ModelId))
            {
                references.Add(("review model", provider, outcome.ModelId?.Trim()));
            }
        }

        references.AddRange(Normalize(request.SelfDelegationModels, []).Select(model => ("copy model", primaryProvider, (string?)model)));

        var catalogs = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (what, provider, model) in references)
        {
            // An automatic agent has no provider until it runs: there is no catalog to check against.
            if (provider.Length == 0)
            {
                continue;
            }

            if (!(await _moduleEnablement.GetAsync(TenantId, provider, cancellationToken)).IsEnabled)
            {
                return $"The provider of a {what} is not enabled for your tenant.";
            }

            if (string.IsNullOrEmpty(model))
            {
                continue;
            }

            if (!catalogs.TryGetValue(provider, out var catalog))
            {
                catalogs[provider] = catalog = await ListProviderModelIdsAsync(provider, cancellationToken);
            }

            if (catalog is { Count: > 0 } && !catalog.Contains(model))
            {
                return $"The {what} '{model}' is not in the catalog of provider '{provider}'.";
            }
        }

        return null;
    }

    /// <summary>The model ids a provider lists (its live catalog, else the prices it is known by); <see langword="null"/> when none can be read.</summary>
    private async ValueTask<IReadOnlySet<string>?> ListProviderModelIdsAsync(string providerName, CancellationToken cancellationToken)
    {
        IReadOnlyList<LariModelInfo> models = [];
        try
        {
            var client = await _chatClients.GetClientAsync(providerName, TenantId, cancellationToken);
            if (client is ILariModelProvider modelProvider)
            {
                models = await modelProvider.ListModelsAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The live catalog is unavailable; the known price list below still answers.
        }

        if (models.Count == 0)
        {
            models = await KnownProviderModels.ListChatModelsAsync(
                HttpContext.RequestServices, providerName, cancellationToken);
        }

        return models.Count == 0 ? null : models.Select(model => model.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryValidateEnum<T>(string? raw, string field, out string? error) where T : struct, Enum
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw) || ParseOptionalEnum<T>(raw) is not null)
        {
            return true;
        }

        error = $"'{raw}' is not a valid {field}. Allowed values: {string.Join(", ", Enum.GetNames<T>())}.";
        return false;
    }

    /// <summary>Parses an enum member by name (case-insensitive); numbers and unknown names give null.</summary>
    private static T? ParseOptionalEnum<T>(string? raw) where T : struct, Enum
    {
        var name = raw?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        foreach (var candidate in Enum.GetNames<T>())
        {
            if (candidate.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return Enum.Parse<T>(candidate);
            }
        }

        return null;
    }

    /// <summary>
    /// The delegation mode and the legacy flag to store. An explicit mode wins and sets the flag to match; the legacy flag
    /// alone switches AllVisibleAgents on or off (off never discards FirstLevelAgents); neither keeps what is stored.
    /// </summary>
    private static (AgentDelegationMode Mode, bool AutoDelegate) ResolveDelegation(SaveAgentRequest request, AgentDefinition? existing)
    {
        if (ParseOptionalEnum<AgentDelegationMode>(request.DelegationMode) is { } mode)
        {
            return (mode, mode == AgentDelegationMode.AllVisibleAgents);
        }

        var storedMode = existing?.DelegationMode ?? AgentDelegationMode.Explicit;
        var storedAuto = existing?.AutoDelegateToAllAgents ?? false;
        if (request.AutoDelegateToAllAgents is { } auto)
        {
            if (auto)
            {
                return (AgentDelegationMode.AllVisibleAgents, true);
            }

            return (storedMode == AgentDelegationMode.AllVisibleAgents ? AgentDelegationMode.Explicit : storedMode, false);
        }

        return (storedAuto && storedMode == AgentDelegationMode.Explicit ? AgentDelegationMode.AllVisibleAgents : storedMode, storedAuto);
    }

    private static AgentResponseSchema ToResponseSchema(SaveAgentResponseSchemaRequest request)
        => new(
            request.Name?.Trim() ?? string.Empty,
            request.Schema.ValueKind is System.Text.Json.JsonValueKind.Undefined ? string.Empty : request.Schema.GetRawText(),
            request.Strict);

    private string? ValidateCliSelection(SaveAgentRequest request, string executionKind)
    {
        if (executionKind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode))
        {
            return "Unknown agent execution type.";
        }

        var catalog = HttpContext.RequestServices.GetService<CliExecutionCatalog>();
        if (catalog is null)
        {
            return "This execution type is not enabled on this server.";
        }

        try
        {
            catalog.Resolve(TenantId, AgentDefinitions.CreateDefault(request.Name, request.Description) with
            {
                ExecutionKind = executionKind,
                ExecutionProfileId = request.ExecutionProfileId?.Trim(),
                ProviderConnectionId = request.ProviderConnectionId?.Trim(),
                ModelId = request.ModelId?.Trim() ?? string.Empty
            });
        }
        catch (Lari.AI.Core.Shared.Errors.LariException ex)
        {
            return ex.Message;
        }

        return null;
    }

    private ModuleDescriptor? FindModelProvider(string? providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return null;

        var trimmedName = providerName.Trim();
        return _moduleRegistry.ListRegistered()
            .FirstOrDefault(module => module.Category == ModuleCategory.ModelProvider
                && (module.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)
                    || module.DisplayName.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)));
    }

    private async ValueTask<IReadOnlyList<AgentId>?> ResolveDelegationTargetsAsync(
        IReadOnlyList<string>? names,
        CancellationToken cancellationToken,
        AgentId? excludeAgentId = null)
    {
        var normalized = Normalize(names, []);
        if (normalized.Count == 0)
        {
            return [];
        }

        var tenantAgents = await _agents.ListAsync(TenantId, cancellationToken);
        var byName = tenantAgents
            .Where(candidate => excludeAgentId is null || candidate.Id != excludeAgentId)
            .GroupBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Id, StringComparer.OrdinalIgnoreCase);

        var resolved = new List<AgentId>(normalized.Count);
        foreach (var name in normalized)
        {
            if (!byName.TryGetValue(name, out var agentId))
            {
                return null;
            }

            resolved.Add(agentId);
        }

        return resolved;
    }

    private async Task<IReadOnlyList<string>?> ResolveKnowledgeBasesAsync(
        IReadOnlyList<string>? requested,
        CancellationToken cancellationToken)
    {
        var names = Normalize(requested, []);
        if (names.Count == 0)
        {
            return [];
        }

        var enabled = (await _ragCatalog.ListCollectionsAsync(
                TenantId,
                cancellationToken))
            .Where(collection => collection.IsEnabled)
            .ToArray();
        // What the run-time check accepts is accepted here; the agent keeps the vector store name, which a rename leaves alone.
        var matches = names
            .Select(name => enabled
                .Where(collection => DefaultAgentKnowledgeBaseResolver.Refers(name, collection))
                .Select(collection => collection.VectorStoreName)
                .ToArray())
            .ToArray();
        return matches.All(found => found.Length > 0)
            ? matches.SelectMany(found => found).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : null;
    }

    private async Task<(Guid? RagPolicyId, Guid? MemoryPolicyId)?> ResolvePolicyBindingsAsync(
        SaveAgentRequest request,
        CancellationToken cancellationToken)
    {
        if (request.RagPolicyId is { } ragPolicyId
            && await _ragPolicies.GetAsync(
                ragPolicyId,
                TenantId,
                cancellationToken) is null)
        {
            return null;
        }

        if (request.MemoryPolicyId is { } memoryPolicyId
            && await _memoryPolicyTemplates.GetAsync(
                memoryPolicyId,
                TenantId,
                cancellationToken) is null)
        {
            return null;
        }

        return (request.RagPolicyId, request.MemoryPolicyId);
    }

    private async Task<IReadOnlyList<AgentSkillBinding>?> ResolveSkillBindingsAsync(
        IReadOnlyList<SaveAgentSkillBindingRequest>? requested,
        CancellationToken cancellationToken,
        IReadOnlyList<AgentSkillBinding>? fallback = null)
    {
        if (requested is null)
        {
            return fallback ?? [];
        }

        var catalog = await _skills.ListAsync(TenantId, cancellationToken: cancellationToken);
        var byKey = catalog.ToDictionary(skill => skill.Key, StringComparer.OrdinalIgnoreCase);
        var bindings = new List<AgentSkillBinding>();
        foreach (var item in requested)
        {
            if (string.IsNullOrWhiteSpace(item.SkillKey)
                || !byKey.TryGetValue(item.SkillKey.Trim(), out var skill))
            {
                return null;
            }

            if (bindings.Any(binding => binding.SkillKey.Equals(skill.Key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var toolOverride = item.ToolOverride?
                .Where(tool => !string.IsNullOrWhiteSpace(tool))
                .Select(tool => tool.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            bindings.Add(new AgentSkillBinding(skill.Key)
            {
                // Omitted keeps what the stored binding says, so a client that does not know the member cannot reset it.
                PreActivated = item.PreActivated
                    ?? fallback?.FirstOrDefault(stored => stored.SkillKey.Equals(skill.Key, StringComparison.OrdinalIgnoreCase))?.PreActivated
                    ?? false,
                IsEnabled = item.IsEnabled,
                ToolOverride = toolOverride is { Length: > 0 } ? toolOverride : null
            });
        }

        return bindings;
    }

    private async Task<object> ToAgentResponseAsync(
        AgentDefinition agent,
        IReadOnlyList<AgentDefinition> defaults,
        IReadOnlyList<AgentDefinition> tenantAgents,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? warnings = null)
        => ToAgentResponse(agent, defaults, tenantAgents, await LoadCustomizationsAsync(cancellationToken), warnings);

    /// <summary>The host definitions and this tenant's overrides, read once for a whole response.</summary>
    private sealed record AgentCustomizations(
        IReadOnlyDictionary<Guid, AgentDefinition> HostAgents,
        IReadOnlyDictionary<Guid, AgentOverride> Overrides)
    {
        public static readonly AgentCustomizations None = new(
            new Dictionary<Guid, AgentDefinition>(), new Dictionary<Guid, AgentOverride>());
    }

    private async Task<AgentCustomizations> LoadCustomizationsAsync(CancellationToken cancellationToken)
    {
        if (_agents is not AgentOverlayRegistry overlay)
        {
            return AgentCustomizations.None;
        }

        var overrides = (await overlay.Overrides.ListAsync(TenantId, cancellationToken))
            .ToDictionary(value => value.AgentId);
        var hosts = overrides.Count == 0
            ? new Dictionary<Guid, AgentDefinition>()
            : (await overlay.ListHostAsync(TenantId, cancellationToken))
                .Where(AgentOverlayRegistry.IsHostDefined)
                .ToDictionary(host => host.Id.Value);
        return new AgentCustomizations(hosts, overrides);
    }

    // Same shape as the MVC responses: camelCase names and enums as strings.
    private static readonly System.Text.Json.JsonSerializerOptions ResponseJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    /// <summary>The values the host (or the module default) gives the customized fields, in the shape of the agent response.</summary>
    private IReadOnlyDictionary<string, System.Text.Json.JsonElement> HostDefaultValues(
        AgentDefinition source,
        IReadOnlyList<string> fields,
        IReadOnlyList<AgentDefinition> defaults,
        IReadOnlyList<AgentDefinition> tenantAgents)
    {
        var values = new Dictionary<string, System.Text.Json.JsonElement>();
        if (fields.Count == 0)
        {
            return values;
        }

        var element = System.Text.Json.JsonSerializer.SerializeToElement(
            ToAgentResponse(source, defaults, tenantAgents, AgentCustomizations.None), ResponseJson);
        foreach (var field in fields)
        {
            if (element.TryGetProperty(field, out var value))
            {
                values[field] = value.Clone();
            }
        }

        return values;
    }

    private static IReadOnlyList<string> InFieldOrder(IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        return AgentOverrideMerger.FieldNames.Where(wanted.Contains).ToArray();
    }

    /// <summary>The highest iteration limit the admin API stores on an agent.</summary>
    private const int MaxAgentIterations = 100;

    private object ToAgentResponse(
        AgentDefinition agent,
        IReadOnlyList<AgentDefinition> defaults,
        IReadOnlyList<AgentDefinition> tenantAgents,
        AgentCustomizations customizations,
        IReadOnlyList<string>? warnings = null)
    {
        var defaultAgent = _moduleAgentCustomization.FindDefault(agent, defaults);
        var effectiveDefault = defaultAgent is null
            ? null
            : _moduleAgentCustomization.ApplyDefault(agent, defaultAgent, defaults, tenantAgents);
        var hostDefined = AgentOverlayRegistry.IsHostDefined(agent);
        var isCustomized = effectiveDefault is not null
            && _moduleAgentCustomization.IsCustomized(agent, effectiveDefault);
        IReadOnlyList<string> customizedFields = [];
        IReadOnlyDictionary<string, System.Text.Json.JsonElement> hostDefault = new Dictionary<string, System.Text.Json.JsonElement>();
        if (hostDefined)
        {
            // A host agent is customized when this tenant has an override; the host definition is what Reset returns to.
            if (customizations.Overrides.TryGetValue(agent.Id.Value, out var customization)
                && customizations.HostAgents.TryGetValue(agent.Id.Value, out var host))
            {
                customizedFields = InFieldOrder(customization.Fields.Keys);
                isCustomized = customizedFields.Count > 0;
                hostDefault = HostDefaultValues(host, customizedFields, defaults, tenantAgents);
            }
        }
        else if (isCustomized)
        {
            // A module agent is compared with its module default.
            customizedFields = InFieldOrder(AgentOverrideMerger.Diff(effectiveDefault!, agent).Keys);
            hostDefault = HostDefaultValues(effectiveDefault!, customizedFields, defaults, tenantAgents);
        }

        var parentAgentIds = tenantAgents
            .Where(candidate => candidate.Id != agent.Id && DelegatesTo(candidate, agent.Id))
            .Select(candidate => candidate.Id.Value)
            .Distinct()
            .ToArray();
        var isRootOrchestrator = agent.Kind == AgentKind.BuiltInDefaultOrchestrator;
        var firstLevelAgentIds = tenantAgents
            .Where(candidate => candidate.Kind != AgentKind.BuiltInDefaultOrchestrator)
            .Where(candidate => !tenantAgents.Any(parent =>
                parent.Kind != AgentKind.BuiltInDefaultOrchestrator
                && parent.Id != candidate.Id
                && DelegatesTo(parent, candidate.Id)))
            .Select(candidate => candidate.Id.Value)
            .Distinct()
            .ToArray();
        var childAgentIds = agent.DelegationMode == AgentDelegationMode.FirstLevelAgents
            ? firstLevelAgentIds
            : tenantAgents
                .Where(candidate => candidate.Id != agent.Id && DelegatesTo(agent, candidate.Id))
                .Select(candidate => candidate.Id.Value)
                .Distinct()
                .ToArray();
        var isFirstLevel = isRootOrchestrator || parentAgentIds.Length == 0;
        var isDelegationOnly = !isRootOrchestrator
            && parentAgentIds.Length > 0
            && childAgentIds.Length == 0;

        return new
        {
            id = agent.Id.Value,
            versionId = agent.VersionId.Value,
            agent.Name,
            agent.Description,
            agent.SystemPrompt,
            agent.ExecutionKind,
            agent.ExecutionProfileId,
            agent.ProviderConnectionId,
            agent.ChatClientName,
            agent.ModelId,
            fallbackModels = agent.FallbackModels
                .Select(reserve => new { reserve.ModelId, reserve.ChatClientName })
                .ToArray(),
            agent.Temperature,
            agent.TopP,
            agent.TopK,
            agent.MaxOutputTokens,
            agent.MaxIterations,
            agent.MaxToolCalls,
            agent.MaxRunSeconds,
            agent.MaxRunCostUsd,
            agent.MaxDelegationDepth,
            agent.MaxToolSeconds,
            toolLimits = agent.ToolLimits ?? [],
            disabledChannels = agent.DisabledChannels,
            replyLanguage = agent.ReplyLanguage ?? AgentReplyLanguages.Default,
            // The limit a run uses when the agent sets none.
            defaultMaxIterations = (HttpContext?.RequestServices.GetService<Lari.AI.Core.Runs.Domain.RuntimeLimits>()
                ?? Lari.AI.Core.Runs.Domain.RuntimeLimits.Default).MaxIterations,
            responseSchema = agent.ResponseSchema is null
                ? null
                : new
                {
                    name = agent.ResponseSchema.Name,
                    schema = System.Text.Json.JsonDocument.Parse(agent.ResponseSchema.SchemaJson).RootElement.Clone(),
                    strict = agent.ResponseSchema.Strict
                },
            reasoningEffort = agent.ReasoningEffort?.ToString(),
            reasoningOutput = agent.ReasoningOutput?.ToString(),
            timeContext = agent.TimeContext.ToString(),
            allowCodeExecution = agent.AllowCodeExecution,
            agent.TaskBudgetTokens,
            outcome = agent.Outcome,
            agent.AllowSelfDelegation,
            agent.SelfDelegationModels,
            agent.AllowDelegationContinuation,
            agent.AllowProblemReports,
            agent.AllowPlans,
            toolExposureMode = agent.ToolExposureMode?.ToString(),
            providerOptions = agent.ProviderOptions ?? new Dictionary<string, string>(),
            agent.IsEnabled,
            hooks =agent.Hooks.Select(hook => new
            {
                hook.Name,
                hook.EventType,
                actionType = hook.Action.Type,
                target = hook.Action.Target,
                hook.IsEnabled,
                hook.Condition,
                arguments = hook.Action.Arguments
            }).ToArray(),
            toolNames =agent.Tools.Select(tool => tool.Name).ToArray(),
            skillBindings = agent.SkillBindings.Select(binding => new
            {
                skillKey = binding.SkillKey,
                binding.IsEnabled,
                toolOverride = binding.ToolOverride,
                preActivated = binding.PreActivated
            }).ToArray(),
            delegationTargetIds = agent.DelegationTargets.Select(id => id.Value).ToArray(),
            parentAgentIds,
            childAgentIds,
            isFirstLevel,
            isDelegationOnly,
            hierarchyRole = isRootOrchestrator
                ? "RootOrchestrator"
                : isDelegationOnly
                    ? "DelegationOnly"
                    : isFirstLevel
                        ? "FirstLevel"
                        : "Intermediate",
            kind = agent.Kind,
            delegationMode = agent.DelegationMode,
            ownerModule = agent.OwnerModule,
            agent.AutoDelegateToAllAgents,
            agent.KnowledgeBases,
            agent.Tags,
            agent.Risk,
            agent.RequiresApproval,
            agent.RequiredRoles,
            agent.RequiredProfiles,
            ragPolicyId = agent.RagPolicyId,
            memoryPolicyId = agent.MemoryPolicyId,
            agent.TenantId,
            createdAt = agent.OriginalCreatedAt ?? agent.CreatedAt,
            isShared = string.IsNullOrWhiteSpace(agent.TenantId),
            hasModuleDefault = defaultAgent is not null,
            isCustomized,
            origin = hostDefined ? "host" : "tenant",
            customizedFields,
            hostDefault,
            // What this save asked for that will not happen at run time; empty except in the answer of a create or an update.
            warnings = warnings ?? []
        };
    }

    private static bool DelegatesTo(AgentDefinition parent, AgentId childId)
        => parent.AutoDelegateToAllAgents
            || parent.DelegationMode == AgentDelegationMode.AllVisibleAgents
            || parent.DelegationTargets.Contains(childId);

    private static IReadOnlyList<string> Normalize(
        IReadOnlyList<string>? values,
        IReadOnlyList<string> fallback)
    {
        var normalized = values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return normalized is { Length: > 0 } ? normalized : fallback;
    }
}

/// <summary>
/// The tenant settings. <c>defaultProfileIds</c> replaces <c>defaultRoles</c> and <c>defaultPermissions</c> (omitted keeps the stored
/// defaults); the type is closed, so a client that still sends the old members gets a 400 instead of a silent no-op.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateSystemSettingsRequest(
    bool SelfRegistrationEnabled,
    bool PasswordRegistrationEnabled,
    bool GoogleAuthenticationEnabled,
    bool GitHubAuthenticationEnabled,
    IReadOnlyList<string>? DefaultProfileIds = null,
    Guid? DefaultAgentId = null,
    DefaultAgentContextSettings? ContextSettings = null,
    UpdatePresentationSettingsRequest? Presentation = null);

/// <summary>
/// Tenant presentation settings. Omitted fields fall back to the defaults
/// (en-US, no currency, UTC) because a write replaces the whole value.
/// </summary>
public sealed record UpdatePresentationSettingsRequest(
    string? Locale = null,
    string? Currency = null,
    string? TimeZone = null);

/// <param name="IsEnabled">Whether memory is enabled for the scope the policy is written to.</param>
/// <param name="RetentionDays">How many days memories are kept; <c>null</c> keeps them without a time limit.</param>
/// <param name="GraphExtraction">The memory graph extraction choices of the tenant (tenant scope only). Absent keeps what is stored; present replaces it.</param>
/// <param name="Embedding">The embedding of the vector tier (tenant scope only). Absent keeps what is stored; present replaces it, and an empty section means the host default. A change that does not match the vectors already stored is refused with 409 until a re-embedding is started.</param>
/// <param name="Scope">Who may recall the memories saved from now on: <c>Shared</c> (every agent of the user) or <c>Agent</c> (only the agent that saved them). Absent keeps what is in effect.</param>
public sealed record UpdateMemoryPolicyRequest(
    bool IsEnabled,
    int? RetentionDays,
    MemoryGraphExtractionPolicyRequest? GraphExtraction = null,
    MemoryEmbeddingPolicyRequest? Embedding = null,
    string? Scope = null);

/// <summary>The ranking settings of the memory search for a tenant or an agent, as sent to <c>PUT api/admin/memory/ranking-policy</c>.</summary>
/// <param name="Strategy">How the tiers are combined into one ranking.</param>
/// <param name="TopKPerBackend">Candidates read from each tier; 1 to 50.</param>
/// <param name="FinalTopK">Memories returned by a search; 1 to 20.</param>
/// <param name="MinScore">Minimum score from 0 to 1; no minimum when <see langword="null"/>.</param>
/// <param name="RecencyHalfLifeHours">Half-life of the recency boost in hours; 0 (the default) disables it, negative is refused.</param>
/// <param name="ImportanceWeight">Share from 0 to 1 of the boost that comes from importance; 0 by default.</param>
/// <param name="EnableCrossEncoderRerank">Whether a model reranks the candidates.</param>
/// <param name="RerankModelId">Name of a registered chat client used to rerank; blank is stored as <see langword="null"/>.</param>
/// <param name="AutoInjectIntoContext">Whether relevant memories are added to the prompt automatically.</param>
/// <param name="AutoInjectTokenBudget">Token budget of the automatic block, 1 to 4000; 1000 when <see langword="null"/>.</param>
/// <param name="TierWeights">Fusion weight per tier (<c>fulltext</c>, <c>vector</c>, <c>graph</c>), each from 0 to 1; defaults when <see langword="null"/> or empty.</param>
/// <param name="RrfK">The <c>k</c> of reciprocal rank fusion, 1 to 1000; 60 when <see langword="null"/>.</param>
/// <param name="RerankCandidates">Candidates the reranker sees, 1 to 50; 20 when <see langword="null"/>.</param>
/// <param name="AutoInjectUsePreviousMessage">Whether a short follow-up message is searched together with the previous one; true by default.</param>
/// <param name="AutoInjectMinScore">Score from 0 to 1 a memory must reach to be added automatically; no minimum when <see langword="null"/>.</param>
public sealed record UpdateMemoryRankingPolicyRequest(
    MemoryRankingStrategyKind Strategy,
    int TopKPerBackend,
    int FinalTopK,
    double? MinScore = null,
    double RecencyHalfLifeHours = 0,
    double ImportanceWeight = MemoryRetrievalLimits.DefaultImportanceWeight,
    bool EnableCrossEncoderRerank = false,
    string? RerankModelId = null,
    bool AutoInjectIntoContext = false,
    int? AutoInjectTokenBudget = null,
    IReadOnlyDictionary<string, double>? TierWeights = null,
    int? RrfK = null,
    int? RerankCandidates = null,
    bool AutoInjectUsePreviousMessage = true,
    double? AutoInjectMinScore = null);

/// <summary>
/// The access of one user: the active flag and the access profiles they hold (replaces the whole list). Both <c>isActive</c> and
/// <c>profileIds</c> are required (<c>400 required_field</c> when absent). Closed: <c>roles</c> or <c>permissions</c> in the body is a 400.
/// <c>version</c> is optional: the <c>version</c> of the user as <c>GET api/admin/users</c> returned it; when given and no longer current the
/// change is refused with <c>409 version_conflict</c>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateUserAccessRequest(
    bool? IsActive,
    IReadOnlyList<string>? ProfileIds,
    long? Version = null);

/// <summary>
/// The body of <c>POST api/admin/agents</c> and <c>PUT api/admin/agents/{agentId}</c>. On update, members documented as keeping the stored value
/// leave it unchanged when they are <see langword="null"/>.
/// </summary>
/// <param name="Name">Display name, required; trimmed. Delegation targets are referenced by this name. The name of a host-defined agent cannot be changed.</param>
/// <param name="Description">Description, required; trimmed.</param>
/// <param name="SystemPrompt">The system prompt; empty when <see langword="null"/>.</param>
/// <param name="ChatClientName">Name or display name of an enabled model-provider module (native <c>lari</c> execution only; ignored for CLI kinds).</param>
/// <param name="ModelId">The model id, required unless the built-in default agent is left automatic.</param>
/// <param name="Temperature">Sampling temperature, 0 to 2; provider default when <see langword="null"/>.</param>
/// <param name="TopP">Nucleus sampling, above 0 up to 1; provider default when <see langword="null"/>.</param>
/// <param name="TopK">Top-K sampling, above 0; provider default when <see langword="null"/>.</param>
/// <param name="MaxOutputTokens">Output token limit, above 0; provider default when <see langword="null"/>.</param>
/// <param name="IsEnabled">Whether the agent can be used.</param>
/// <param name="ToolNames">Names of tools of the tenant the agent may call; an unknown name is refused.</param>
/// <param name="KnowledgeBases">Enabled RAG collections of the tenant, each by vector store name, name or id (stored as the vector store name); an unknown or disabled one is refused.</param>
/// <param name="Tags">Free tags; blanks and case-insensitive duplicates are removed.</param>
/// <param name="DelegationTargetNames">Names of tenant agents this agent may delegate to; an unknown name, or the agent itself on update, is refused.</param>
/// <param name="RagPolicyId">Id of a RAG policy of the tenant to bind.</param>
/// <param name="MemoryPolicyId">Id of a memory policy template of the tenant to bind.</param>
/// <param name="AutoDelegateToAllAgents">Legacy flag equal to the <c>AllVisibleAgents</c> delegation mode; conflicts with an explicit <paramref name="DelegationMode"/> that disagrees.</param>
/// <param name="Risk">Risk level of the agent as a tool; on update <see langword="null"/> keeps the stored value, on create it is <c>ReadOnly</c>.</param>
/// <param name="RequiresApproval">Whether running it needs approval; on update <see langword="null"/> keeps the stored value, on create it is false.</param>
/// <param name="RequiredRoles">Roles required to use the agent; on update <see langword="null"/> keeps the stored list.</param>
/// <param name="RequiredProfiles">Access profiles required to use the agent; on update <see langword="null"/> keeps the stored list.</param>
/// <param name="SkillBindings">Skills bound to the agent; <see langword="null"/> keeps the stored bindings on update. A key that is not in the tenant's skill catalog is refused.</param>
/// <param name="ExecutionKind">Execution type: <c>lari</c> (default on create; the stored one on update), <c>claude-code</c>, <c>codex</c> or <c>opencode</c>.</param>
/// <param name="ExecutionProfileId">The CLI execution profile (CLI kinds only).</param>
/// <param name="ProviderConnectionId">The CLI provider connection (CLI kinds only).</param>
/// <param name="Hooks">Hook definitions; <see langword="null"/> keeps the stored hooks on update, a list (even empty) replaces them.</param>
/// <param name="ResponseSchema">The JSON Schema the final answer must follow (native execution only); <see langword="null"/> keeps the stored one on update.</param>
/// <param name="ClearResponseSchema">True removes the stored response schema.</param>
/// <param name="ReasoningEffort">A <c>ReasoningEffort</c> member name (case-insensitive; native execution only); <see langword="null"/> keeps the stored value on update.</param>
/// <param name="ClearReasoningEffort">True removes the stored reasoning effort.</param>
/// <param name="ReasoningOutput">A <c>ReasoningOutput</c> member name (case-insensitive; native execution only); <see langword="null"/> keeps the stored value on update.</param>
/// <param name="ClearReasoningOutput">True removes the stored reasoning output.</param>
/// <param name="TimeContext">An <c>AgentTimeContext</c> member name (case-insensitive; native execution only); <see langword="null"/> keeps the stored value on update.</param>
/// <param name="DelegationMode">An <see cref="AgentDelegationMode"/> member name (case-insensitive); wins over <paramref name="AutoDelegateToAllAgents"/>.</param>
/// <param name="ProviderOptions">Per-agent provider settings (agent-overridable, non-secret parameters of the provider module); <see langword="null"/> keeps them while the provider is unchanged, a map (even empty) replaces them.</param>
/// <param name="MaxIterations">Most model iterations one run of the agent may use, 1 to 100; <see langword="null"/> keeps the stored value on update and means the host's limit on create.</param>
/// <param name="ClearMaxIterations">True removes the stored iteration limit.</param>
/// <param name="AllowCodeExecution">Lets the model run code on Anthropic's servers and call read-only tools from it, so tool data leaves the host (native execution only); <see langword="null"/> keeps the stored value on update and means off on create.</param>
/// <param name="TaskBudgetTokens">Token budget of one run the model is told about, at least 20000 (native execution only); <see langword="null"/> keeps the stored value on update.</param>
/// <param name="ClearTaskBudget">True removes the stored task budget.</param>
/// <param name="Outcome">Rubric the final answer is reviewed against (native execution only); <see langword="null"/> keeps the stored one on update.</param>
/// <param name="ClearOutcome">True removes the stored rubric.</param>
/// <param name="AllowSelfDelegation">Lets the agent hand tasks to copies of itself (native execution only); <see langword="null"/> keeps the stored value on update and means off on create.</param>
/// <param name="SelfDelegationModels">Models the copy may run on; <see langword="null"/> keeps the stored list on update.</param>
/// <param name="AllowDelegationContinuation">Lets the agent send a follow-up to a child that finished (native execution only); <see langword="null"/> keeps the stored value on update and means off on create.</param>
/// <param name="AllowPlans">Offers the agent <c>plan_start</c> (native execution only); <see langword="null"/> keeps the stored value on update and means off on create.</param>
/// <param name="AllowProblemReports">Lets the agent report problems from unattended runs (native execution only); <see langword="null"/> keeps the stored value on update and means off on create.</param>
/// <param name="ToolExposureMode"><c>Deferred</c> or <c>PermittedOnly</c>; <see langword="null"/> keeps the stored value on update and means the server's setting on create.</param>
/// <param name="ClearToolExposureMode">True goes back to the server's setting.</param>
/// <param name="MaxToolCalls">Most tool calls one run of the agent may make, 1 to 100; <see langword="null"/> keeps the stored value on update and means the host's limit on create.</param>
/// <param name="ClearMaxToolCalls">True removes the stored tool call limit.</param>
/// <param name="FallbackModels">Ordered reserve models (native execution only; off when empty), at most three, each in an enabled provider's catalog and distinct from the main model; <see langword="null"/> keeps the stored list on update, a list (even empty) replaces it.</param>
/// <param name="MaxRunSeconds">Time limit of one run of the agent; null keeps the stored value.</param>
/// <param name="ClearMaxRunSeconds">Removes the agent's own time limit.</param>
/// <param name="MaxRunCostUsd">Cost ceiling of one run of the agent; null keeps the stored value.</param>
/// <param name="ClearMaxRunCostUsd">Removes the agent's own cost ceiling.</param>
/// <param name="MaxDelegationDepth">Delegation depth of the agent's runs; null keeps the stored value.</param>
/// <param name="ClearMaxDelegationDepth">Removes the agent's own delegation depth.</param>
/// <param name="MaxToolSeconds">Longest one tool call of the agent may take, in seconds; null keeps the stored value.</param>
/// <param name="ClearMaxToolSeconds">Removes the agent's own tool call time.</param>
/// <param name="ToolLimits">Limits of single tools; null keeps the stored ones and an empty list removes them.</param>
/// <param name="DisabledChannels">Channels the agent does not serve (<c>web</c>, <c>whatsapp</c>, <c>alexa</c>, <c>api</c>); null keeps the stored ones and an empty list serves all.</param>
/// <param name="ReplyLanguage"><c>pt-BR</c> (the default) or <c>en-US</c>; null keeps the stored value.</param>
public sealed record SaveAgentRequest(
    string Name,
    string Description,
    string? SystemPrompt,
    string? ChatClientName,
    string? ModelId,
    float? Temperature,
    float? TopP,
    int? TopK,
    int? MaxOutputTokens,
    bool IsEnabled,
    IReadOnlyList<string>? ToolNames,
    IReadOnlyList<string>? KnowledgeBases,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<string>? DelegationTargetNames = null,
    Guid? RagPolicyId = null,
    Guid? MemoryPolicyId = null,
    bool? AutoDelegateToAllAgents = null,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(NamedEnumConverter<ToolRisk>))] ToolRisk? Risk = null,
    bool? RequiresApproval = null,
    IReadOnlyList<string>? RequiredRoles = null,
    IReadOnlyList<string>? RequiredProfiles = null,
    IReadOnlyList<SaveAgentSkillBindingRequest>? SkillBindings = null,
    string? ExecutionKind = null,
    string? ExecutionProfileId = null,
    string? ProviderConnectionId = null,
    IReadOnlyList<SaveAgentHookRequest>? Hooks = null,
    SaveAgentResponseSchemaRequest? ResponseSchema = null,
    bool? ClearResponseSchema = null,
    string? ReasoningEffort = null,
    bool? ClearReasoningEffort = null,
    string? ReasoningOutput = null,
    bool? ClearReasoningOutput = null,
    string? DelegationMode = null,
    IReadOnlyDictionary<string, string>? ProviderOptions = null,
    IReadOnlyList<SaveAgentFallbackModelRequest>? FallbackModels = null,
    string? TimeContext = null,
    int? MaxIterations = null,
    bool? ClearMaxIterations = null,
    bool? AllowCodeExecution = null,
    int? TaskBudgetTokens = null,
    bool? ClearTaskBudget = null,
    SaveAgentOutcomeRequest? Outcome = null,
    bool? ClearOutcome = null,
    bool? AllowSelfDelegation = null,
    IReadOnlyList<string>? SelfDelegationModels = null,
    bool? AllowDelegationContinuation = null,
    bool? AllowProblemReports = null,
    string? ToolExposureMode = null,
    bool? ClearToolExposureMode = null,
    bool? AllowPlans = null,
    int? MaxToolCalls = null,
    bool? ClearMaxToolCalls = null,
    int? MaxRunSeconds = null,
    bool? ClearMaxRunSeconds = null,
    decimal? MaxRunCostUsd = null,
    bool? ClearMaxRunCostUsd = null,
    int? MaxDelegationDepth = null,
    bool? ClearMaxDelegationDepth = null,
    int? MaxToolSeconds = null,
    bool? ClearMaxToolSeconds = null,
    IReadOnlyList<Lari.AI.Core.Agents.Domain.AgentToolLimit>? ToolLimits = null,
    IReadOnlyList<string>? DisabledChannels = null,
    string? ReplyLanguage = null);

/// <summary>The rubric in <see cref="SaveAgentRequest.Outcome"/>; see <see cref="AgentOutcome"/> for the meaning and the limits of each member.</summary>
public sealed record SaveAgentOutcomeRequest(
    IReadOnlyList<SaveAgentOutcomeCriterionRequest>? Criteria,
    int MaxAttempts = 3,
    double PassScore = 8,
    int MinCriterionScore = 5,
    string? ChatClientName = null,
    string? ModelId = null,
    decimal? MaxCostUsd = null);

/// <summary>One criterion of <see cref="SaveAgentOutcomeRequest"/>.</summary>
public sealed record SaveAgentOutcomeCriterionRequest(string? Name, string? Description = null);

/// <summary>A reserve model in <see cref="SaveAgentRequest.FallbackModels"/>.</summary>
/// <param name="ModelId">Model id sent to the reserve provider.</param>
/// <param name="ChatClientName">Name or display name of an enabled model-provider module; blank keeps the agent's own provider.</param>
public sealed record SaveAgentFallbackModelRequest(string ModelId, string? ChatClientName = null);

/// <summary>The JSON Schema the agent's final answer must follow. <c>Schema</c> is the schema document itself.</summary>
public sealed record SaveAgentResponseSchemaRequest(
    string Name,
    System.Text.Json.JsonElement Schema,
    bool Strict = true);

/// <summary>A skill bound to an agent in <see cref="SaveAgentRequest.SkillBindings"/>.</summary>
/// <param name="SkillKey">The key of a skill in the tenant's catalog (case-insensitive); a repeated key is bound once.</param>
/// <param name="IsEnabled">Whether the binding is active.</param>
/// <param name="ToolOverride">Tool names that replace the skill's own tools for this agent; blanks and duplicates are removed and an empty list means no override.</param>
/// <param name="PreActivated">Whether the skill is active from the first turn of every run, with no <c>read_skill</c> round; <see langword="null"/>
/// keeps what the stored binding says (<see langword="false"/> for a new one).</param>
public sealed record SaveAgentSkillBindingRequest(
    string SkillKey,
    bool IsEnabled = true,
    IReadOnlyList<string>? ToolOverride = null,
    bool? PreActivated = null);

/// <summary>The body of <c>POST api/admin/budgets</c> and <c>PUT api/admin/budgets/{budgetId}</c>.</summary>
/// <param name="UserId">The user the budget applies to; blank means the whole tenant. Must belong to the tenant.</param>
/// <param name="LimitType">Whether the limit is a currency amount or a token count.</param>
/// <param name="Limit">The cap of the period; must be above 0. A token budget that sets <c>MaxTokensPerConversation</c> or <c>MaxTokensPerEmbedding</c> may use 0, which means no aggregate cap for the period (only the per-conversation and per-embedding limits apply).</param>
/// <param name="Period">The window over which usage accumulates.</param>
/// <param name="AlertThreshold">Fraction of the limit at which an alert is raised; above 0 up to 1.</param>
/// <param name="IsActive">Whether the budget is enforced.</param>
/// <param name="Currency">Currency code; required (and upper-cased) for a currency budget, ignored for a token budget, which is stored as <c>TOKENS</c>.</param>
/// <param name="AgentId">Id (a GUID) of a tenant agent the budget applies to; blank for all agents.</param>
/// <param name="MaxTokensPerConversation">Token cap per conversation; positive when set.</param>
/// <param name="MaxTokensPerEmbedding">Token cap per embedding request; positive when set.</param>
/// <param name="MaxTokensTotal">Token cap for the period; positive when set. A token budget needs at least one of the three token limits.</param>
public sealed record SaveBudgetRequest(
    string? UserId,
    BudgetLimitType LimitType,
    decimal Limit,
    BudgetPeriod Period,
    decimal AlertThreshold,
    bool IsActive,
    string Currency,
    string? AgentId = null,
    int? MaxTokensPerConversation = null,
    int? MaxTokensPerEmbedding = null,
    int? MaxTokensTotal = null);
