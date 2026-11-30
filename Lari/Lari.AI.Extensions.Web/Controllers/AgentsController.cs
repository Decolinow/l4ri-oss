using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The agents the caller may run, for the chat's agent picker. Any authenticated caller with a tenant claim reaches it (401 without the
/// claim) and the action itself requires <c>lari.runs.execute</c>.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/[controller]")]
public sealed class AgentsController : ControllerBase
{
    private readonly IAgentRegistry _registry;
    private readonly ISystemSettingsStore _settings;

    private readonly IDefaultAgentProviderResolver? _providerResolver;

    /// <summary>Builds the controller.</summary>
    /// <param name="registry">Agent definitions of the tenant.</param>
    /// <param name="settings">Tenant system settings; the default agent id is read from here.</param>
    /// <param name="providerResolver">Optional resolver of the provider and model the default agent will use when it pins none; without it that detail is omitted.</param>
    public AgentsController(
        IAgentRegistry registry,
        ISystemSettingsStore settings,
        IDefaultAgentProviderResolver? providerResolver = null)
    {
        _registry = registry;
        _settings = settings;
        _providerResolver = providerResolver;
    }

    /// <summary>
    /// <c>GET api/lari/agents</c>: the enabled agents of the caller's tenant that the caller may run (<see cref="AgentAccessPolicy"/>), ordered by
    /// name. Requires <c>lari.runs.execute</c> (403 otherwise).
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// 200 with an array of <c>{ id, name, description, versionId, isDefault, resolvedProvider }</c>. The default agent is the one configured in the
    /// tenant settings when visible, otherwise the built-in default orchestrator (or the agent named <c>DefaultAgent</c>). <c>resolvedProvider</c>
    /// is only set on that agent: <c>{ source: pinned|automatic|none, provider, displayName, model }</c>.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (!LariAuthorization.Has(User, LariPermissions.RunsExecute))
        {
            return Forbid();
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var configured = await _settings.GetAsync(tenantId, cancellationToken);
        var visible = (await _registry.ListAsync(tenantId, cancellationToken))
            .Where(agent => agent.IsEnabled && AgentAccessPolicy.CanRun(User, agent))
            .OrderBy(agent => agent.Name)
            .ToArray();
        var defaultId = configured.DefaultAgentId;
        if (!defaultId.HasValue || visible.All(agent => agent.Id.Value != defaultId.Value))
        {
            defaultId = visible.FirstOrDefault(agent =>
                agent.Kind == AgentKind.BuiltInDefaultOrchestrator
                || agent.Name.Equals("DefaultAgent", StringComparison.OrdinalIgnoreCase))?.Id.Value;
        }

        var items = new List<object>();
        foreach (var a in visible)
        {
            items.Add(new
            {
                Id = a.Id.Value,
                a.Name,
                a.Description,
                VersionId = a.VersionId.Value,
                IsDefault = a.Id.Value == defaultId,
                // Which provider and model the chat will use for the default agent: pinned by the agent, or resolved
                // automatically for this tenant. Null for every other agent.
                ResolvedProvider = a.Id.Value == defaultId ? await DescribeProviderAsync(a, tenantId, cancellationToken) : null
            });
        }

        return Ok(items);
    }

    private async Task<IReadOnlyDictionary<string, string?>?> DescribeProviderAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(agent.ChatClientName))
        {
            return Describe("pinned", agent.ChatClientName, agent.ChatClientName, agent.ModelId);
        }

        if (agent.Kind != AgentKind.BuiltInDefaultOrchestrator || _providerResolver is null)
        {
            return null;
        }

        var resolution = await _providerResolver.ResolveAsync(tenantId, cancellationToken);
        return resolution is null
            ? Describe("none", null, null, null)
            : Describe("automatic", resolution.Provider, resolution.DisplayName, resolution.Model);
    }

    private static IReadOnlyDictionary<string, string?> Describe(string source, string? provider, string? displayName, string? model)
        => new Dictionary<string, string?> { ["source"] = source, ["provider"] = provider, ["displayName"] = displayName, ["model"] = model };
}
