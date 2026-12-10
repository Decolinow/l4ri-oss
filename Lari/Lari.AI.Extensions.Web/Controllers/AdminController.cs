using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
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
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using System.Text.Json.Serialization;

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

        var settings = new LariSystemSettings(
            TenantId,
            request.SelfRegistrationEnabled,
            request.PasswordRegistrationEnabled,
            request.GoogleAuthenticationEnabled,
            request.GitHubAuthenticationEnabled,
            request.DefaultAgentId,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown")
        {
            DefaultAgentContext = request.ContextSettings ?? currentSettings.DefaultAgentContext,
            Presentation = presentation,
            DefaultProfileIds = defaultProfileIds
        };
        await _settings.UpsertAsync(settings, cancellationToken);
        if (defaultsChanged)
        {
            // The registration defaults decide what a new account holds, not what an existing one does, but every cache of the tenant's
            // access is told, so a change of the defaults is never the one thing a replica missed.
            await _access.InvalidateAsync(TenantId, AccessInvalidationReasons.Profile, cancellationToken);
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

        return Ok(await _access.DescribeUserAsync(TenantId, change.Value!.Account.Profile, cancellationToken));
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
        var defaults = _moduleAgentCustomization.GetDefaults(TenantId);
        var customizations = await LoadCustomizationsAsync(cancellationToken);
        return Ok(agents
            .OrderBy(agent => agent.Name)
            .Select(agent => ToAgentResponse(agent, defaults, agents, customizations)));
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
            .Where(m => m.Category == ModuleCategory.ModelProvider)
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

        var executionKind = NormalizeExecutionKind(request.ExecutionKind, AgentExecutionKinds.Lari);
        var validation = await ValidateAgentAsync(request, executionKind, cancellationToken);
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
            Temperature = request.Temperature,
            TopP = request.TopP,
            TopK = request.TopK,
            MaxOutputTokens = request.MaxOutputTokens,
            ResponseSchema = request.ResponseSchema is null ? null : ToResponseSchema(request.ResponseSchema),
            IsEnabled = request.IsEnabled,
            ReasoningEffort = isLari ? ParseOptionalEnum<ReasoningEffort>(request.ReasoningEffort) : null,
            ReasoningOutput = isLari ? ParseOptionalEnum<ReasoningOutput>(request.ReasoningOutput) : null,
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
        var defaults = _moduleAgentCustomization.GetDefaults(TenantId);
        return CreatedAtAction(nameof(ListAgents), ToAgentResponse(agent, defaults, [agent], AgentCustomizations.None));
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

        // existing is the effective agent: for a host-defined agent the host definition with this tenant's customization.
        var existing = await _agents.GetAsync(
            new AgentId(agentId), TenantId,
            cancellationToken: cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        var hostDefined = AgentOverlayRegistry.IsHostDefined(existing);
        if (hostDefined)
        {
            // An edit of a host-defined agent is stored as this tenant's override (a field-level patch); the shared
            // definition is never rewritten. The name is how the platform finds the agent, so it stays the host's.
            if (_agents is not AgentOverlayRegistry)
            {
                return Conflict(new { message = "This host does not support customizing host-defined agents." });
            }

            if (!string.Equals(request.Name?.Trim(), existing.Name, StringComparison.Ordinal))
            {
                return BadRequest(new { message = "The name of a host-defined agent cannot be changed." });
            }
        }
        else if (!existing.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        var executionKind = NormalizeExecutionKind(request.ExecutionKind, existing.ExecutionKind);
        // The built-in DefaultAgent may stay "automatic": no provider and no model, resolved per tenant at run time.
        var allowAutomatic = hostDefined && existing.Kind == AgentKind.BuiltInDefaultOrchestrator;
        var validation = await ValidateAgentAsync(request, executionKind, cancellationToken, allowAutomatic);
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
            cancellationToken,
            excludeAgentId: existing.Id);
        if (delegationTargets is null)
        {
            return BadRequest(new
            {
                message = "One or more delegation agents do not exist in this tenant, or the agent was referenced as its own delegation target."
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

        var skillBindings = await ResolveSkillBindingsAsync(
            request.SkillBindings,
            cancellationToken,
            existing.SkillBindings);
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
            Temperature = request.Temperature,
            TopP = request.TopP,
            TopK = request.TopK,
            MaxOutputTokens = request.MaxOutputTokens,
            // null keeps the stored schema, so an older client that does not send the member never drops it;
            // ClearResponseSchema removes it. A CLI agent has no native response schema, so switching to one clears it.
            ResponseSchema = !isLari || request.ClearResponseSchema == true
                ? null
                : request.ResponseSchema is null ? existing.ResponseSchema : ToResponseSchema(request.ResponseSchema),
            IsEnabled = request.IsEnabled,
            // null keeps the stored value, Clear* removes it. A CLI agent has no native reasoning options.
            ReasoningEffort = !isLari || request.ClearReasoningEffort == true
                ? null
                : ParseOptionalEnum<ReasoningEffort>(request.ReasoningEffort) ?? existing.ReasoningEffort,
            ReasoningOutput = !isLari || request.ClearReasoningOutput == true
                ? null
                : ParseOptionalEnum<ReasoningOutput>(request.ReasoningOutput) ?? existing.ReasoningOutput,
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
            return await SaveHostAgentOverrideAsync(existing, updated, cancellationToken);
        }

        await mutable.RegisterAsync(updated, cancellationToken);
        var defaults = _moduleAgentCustomization.GetDefaults(TenantId);
        var tenantAgents = (await _agents.ListAsync(TenantId, cancellationToken))
            .Select(agent => agent.Id == existing.Id ? updated : agent)
            .ToArray();
        return Ok(await ToAgentResponseAsync(updated, defaults, tenantAgents, cancellationToken));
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
        var defaults = _moduleAgentCustomization.GetDefaults(TenantId);
        var tenantAgents = (await _agents.ListAsync(TenantId, cancellationToken)).ToArray();
        return Ok(await ToAgentResponseAsync(result, defaults, tenantAgents, cancellationToken));
    }

    private async Task RecordAgentOverrideAuditAsync(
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
        var defaults = _moduleAgentCustomization.GetDefaults(TenantId);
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
        var defaults = _moduleAgentCustomization.GetDefaults(TenantId);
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

        return await mutable.DeleteAsync(
            new AgentId(agentId),
            TenantId,
            cancellationToken)
            ? NoContent()
            : NotFound();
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
    public async Task<IActionResult> ListBudgets(CancellationToken cancellationToken)
        => Ok(await _budgets.ListAsync(TenantId, cancellationToken));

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
    public async Task<IActionResult> GetBudgetProgress(CancellationToken cancellationToken)
        => Ok(await _budgetProgress.GetReportAsync(TenantId, cancellationToken));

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
    /// given by <paramref name="agentId"/>, and returns <c>200</c> in the shape of the read. Errors: <c>400</c> when <c>retentionDays</c> is below 1,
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
        if (request.RetentionDays is < 1)
        {
            return BadRequest(new { message = "RetentionDays must be positive when provided." });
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

        var policy = new MemoryGovernancePolicy(
            TenantId,
            scopedAgentId,
            request.IsEnabled,
            request.RetentionDays.HasValue ? TimeSpan.FromDays(request.RetentionDays.Value) : null,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            graph is { IsDefault: false } ? graph : null,
            embedding is { IsDefault: false } ? embedding : null);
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
                cancellationToken);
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
                cancellationToken);
        }

        return Ok(ToMemoryPolicyResponse(policy, scopedAgentId is null, await DescribeEmbeddingAsync(policy, scopedAgentId is null, cancellationToken)));
    }

    /// <summary>
    /// <c>GET api/admin/memory-policy/audit</c> (policy <c>lari.knowledge.manage</c>). Returns <c>200</c> with the memory audit entries of the tenant,
    /// optionally of one user. <paramref name="limit"/> defaults to 50 when it is zero or negative and is capped at 500.
    /// </summary>
    /// <param name="userId">Restricts the entries to this user.</param>
    /// <param name="limit">The maximum number of entries.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.KnowledgeManage)]
    [HttpGet("memory-policy/audit")]
    public async Task<IActionResult> ListMemoryAudit(
        [FromQuery] string? userId,
        [FromQuery] int limit,
        CancellationToken cancellationToken)
    {
        var entries = await _memoryAudit.ListAsync(
            TenantId,
            userId,
            limit <= 0 ? 50 : Math.Min(limit, 500),
            cancellationToken);
        return Ok(entries);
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
            request.AutoInjectUsePreviousMessage);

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
    /// <c>GET api/admin/analytics/usage</c> (policy <c>lari.usage.read</c>). Returns <c>200</c> with the usage report of the tenant. The window is
    /// <paramref name="since"/> to <paramref name="until"/>, defaulting to the last 30 days ending now. Returns <c>400</c> when <c>since</c> is after
    /// <c>until</c> or when <paramref name="source"/> is neither <c>auto</c> nor <c>raw</c>.
    /// </summary>
    /// <param name="since">Start of the window; 30 days before <paramref name="until"/> when omitted.</param>
    /// <param name="until">End of the window; now when omitted.</param>
    /// <param name="source"><c>auto</c> (default) reads rolled-up days from the rollups; <c>raw</c> reads the whole window from the raw stores.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.UsageRead)]
    [HttpGet("analytics/usage")]
    public async Task<IActionResult> GetUsageAnalytics(
        [FromQuery] DateTimeOffset? since,
        [FromQuery] DateTimeOffset? until,
        [FromQuery] string? source,
        CancellationToken cancellationToken)
    {
        var effectiveUntil = until ?? DateTimeOffset.UtcNow;
        var effectiveSince = since ?? effectiveUntil.AddDays(-30);
        if (effectiveSince > effectiveUntil)
        {
            return BadRequest(new { message = "'since' must be earlier than 'until'." });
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

    /// <summary>
    /// <c>GET api/admin/security-audit</c> (policy <c>lari.audit.read</c>). Returns <c>200</c> with the security audit entries of the tenant,
    /// optionally of one user. <paramref name="limit"/> defaults to 50 when it is zero or negative and is capped at 500.
    /// </summary>
    /// <param name="userId">Restricts the entries to this user.</param>
    /// <param name="limit">The maximum number of entries.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    [Authorize(Policy = LariPermissions.AuditRead)]
    [HttpGet("security-audit")]
    public async Task<IActionResult> ListSecurityAudit(
        [FromQuery] string? userId,
        [FromQuery] int limit,
        CancellationToken cancellationToken)
    {
        var entries = await _securityAudit.ListAsync(
            TenantId,
            userId,
            limit <= 0 ? 50 : Math.Min(limit, 500),
            cancellationToken);
        return Ok(entries);
    }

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
            RetentionDays = policy.RetentionPeriod.HasValue
                ? (int?)policy.RetentionPeriod.Value.TotalDays
                : null,
            policy.UpdatedAt,
            policy.UpdatedBy,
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

        if (!TryValidateEnum<ReasoningEffort>(request.ReasoningEffort, "reasoningEffort", out var effortError))
        {
            return effortError;
        }

        if (!TryValidateEnum<ReasoningOutput>(request.ReasoningOutput, "reasoningOutput", out var outputError))
        {
            return outputError;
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

        var allowed = (await _ragCatalog.ListCollectionsAsync(
                TenantId,
                cancellationToken))
            .Where(collection => collection.IsEnabled)
            .Select(collection => collection.VectorStoreName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.All(allowed.Contains) ? names : null;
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
        CancellationToken cancellationToken)
        => ToAgentResponse(agent, defaults, tenantAgents, await LoadCustomizationsAsync(cancellationToken));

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

    private object ToAgentResponse(
        AgentDefinition agent,
        IReadOnlyList<AgentDefinition> defaults,
        IReadOnlyList<AgentDefinition> tenantAgents,
        AgentCustomizations customizations)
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
            agent.Temperature,
            agent.TopP,
            agent.TopK,
            agent.MaxOutputTokens,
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
                toolOverride = binding.ToolOverride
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
            hostDefault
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
public sealed record UpdateMemoryPolicyRequest(
    bool IsEnabled,
    int? RetentionDays,
    MemoryGraphExtractionPolicyRequest? GraphExtraction = null,
    MemoryEmbeddingPolicyRequest? Embedding = null);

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
public sealed record UpdateMemoryRankingPolicyRequest(
    MemoryRankingStrategyKind Strategy,
    int TopKPerBackend,
    int FinalTopK,
    double? MinScore = null,
    double RecencyHalfLifeHours = 0,
    double ImportanceWeight = 0,
    bool EnableCrossEncoderRerank = false,
    string? RerankModelId = null,
    bool AutoInjectIntoContext = false,
    int? AutoInjectTokenBudget = null,
    IReadOnlyDictionary<string, double>? TierWeights = null,
    int? RrfK = null,
    int? RerankCandidates = null,
    bool AutoInjectUsePreviousMessage = true);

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
/// <param name="KnowledgeBases">Vector store names of enabled RAG collections of the tenant; an unknown or disabled one is refused.</param>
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
/// <param name="DelegationMode">An <see cref="AgentDelegationMode"/> member name (case-insensitive); wins over <paramref name="AutoDelegateToAllAgents"/>.</param>
/// <param name="ProviderOptions">Per-agent provider settings (agent-overridable, non-secret parameters of the provider module); <see langword="null"/> keeps them while the provider is unchanged, a map (even empty) replaces them.</param>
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
    IReadOnlyDictionary<string, string>? ProviderOptions = null);

/// <summary>The JSON Schema the agent's final answer must follow. <c>Schema</c> is the schema document itself.</summary>
public sealed record SaveAgentResponseSchemaRequest(
    string Name,
    System.Text.Json.JsonElement Schema,
    bool Strict = true);

/// <summary>A skill bound to an agent in <see cref="SaveAgentRequest.SkillBindings"/>.</summary>
/// <param name="SkillKey">The key of a skill in the tenant's catalog (case-insensitive); a repeated key is bound once.</param>
/// <param name="IsEnabled">Whether the binding is active.</param>
/// <param name="ToolOverride">Tool names that replace the skill's own tools for this agent; blanks and duplicates are removed and an empty list means no override.</param>
public sealed record SaveAgentSkillBindingRequest(
    string SkillKey,
    bool IsEnabled = true,
    IReadOnlyList<string>? ToolOverride = null);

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
