using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.Protocols;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// What the MCP and A2A endpoints share: the checks made before any protocol message is read. A call needs a personal access token
/// (so it always runs under that token's permission ceiling) with <c>lari.runs.execute</c>.
/// </summary>
public abstract class AgentProtocolController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly ExposedAgentRuns _runs;

    private protected AgentProtocolController(
        IAgentRunOrchestrator orchestrator,
        IAgentRegistry agentRegistry,
        IRunStore runStore,
        IRunEventBus runEventBus,
        IAgentRunEventStore eventStore,
        IAgentRuntime agentRuntime,
        IRunCancellationStore cancellationStore,
        IConfiguration configuration,
        ILogger logger,
        IDistributedLockService? locks,
        RunDrainTracker? drain,
        IGuardrailEvaluator? guardrails)
    {
        _configuration = configuration;
        _runs = new ExposedAgentRuns(
            orchestrator, agentRegistry, runStore, runEventBus, eventStore, agentRuntime, cancellationStore, logger, locks, drain, guardrails,
            () => AgentProtocolOptions.From(configuration));
    }

    private protected ExposedAgentRuns Runs => _runs;

    private protected AgentProtocolOptions Options => AgentProtocolOptions.From(_configuration);

    /// <summary>Where a person approves a paused call: the approvals screen of the web app.</summary>
    private protected string ApprovalsUrl => FrontendOrigin.Resolve(_configuration) + "/approvals";

    /// <summary>
    /// Whether what <see cref="Admit"/> and the agent lookup allowed still holds now: the token of this request authenticates with
    /// <c>lari.runs.execute</c>, and its owner may still run the enabled agent.
    /// </summary>
    private protected async Task<bool> StillAllowedAsync(ProtocolCaller caller, Guid agentId, CancellationToken cancellationToken)
    {
        var user = caller.User;
        const string bearerPrefix = "Bearer ";
        var authorization = Request.Headers.Authorization.ToString();
        if (HttpContext.RequestServices.GetService<PersonalAccessTokenService>() is { } tokens
            && authorization.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase)
            && PersonalAccessTokenService.LooksLikeToken(authorization[bearerPrefix.Length..].Trim()))
        {
            if (await tokens.AuthenticateAsync(authorization[bearerPrefix.Length..].Trim(), cancellationToken) is not { } principal)
            {
                return false;
            }

            var profile = principal.Profile;
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, profile.UserId),
                new(LariClaimTypes.TenantId, profile.TenantId)
            };
            claims.AddRange(profile.Permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission)));
            claims.AddRange(profile.ProfileIds.Select(profileId => new Claim(LariClaimTypes.Profile, profileId)));
            user = new ClaimsPrincipal(new ClaimsIdentity(claims, user.Identity?.AuthenticationType ?? "LariBearer"));
        }

        return LariAuthorization.Has(user, LariPermissions.RunsExecute)
            && await Runs.FindAgentAsync(caller with { User = user }, agentId, cancellationToken) is not null;
    }

    /// <summary>The refusal of a request (a switched-off endpoint reads as absent), or the caller it acts for.</summary>
    private protected (IActionResult? Refusal, ProtocolCaller Caller) Admit(bool enabled)
    {
        var caller = new ProtocolCaller(
            User,
            User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty);
        if (!enabled)
        {
            return (NotFound(), caller);
        }

        if (!Options.AllowsOrigin(Request.Headers.Origin.ToString()))
        {
            return (StatusCode(StatusCodes.Status403Forbidden, new { message = "This origin is not allowed." }), caller);
        }

        if (User.FindFirstValue(LariClaimTypes.AuthMethod) != LariClaimTypes.AuthMethodPersonalToken
            || string.IsNullOrWhiteSpace(caller.UserId)
            || !LariAuthorization.Has(User, LariPermissions.RunsExecute))
        {
            return (
                StatusCode(StatusCodes.Status403Forbidden, new { message = "A personal access token with lari.runs.execute is required." }),
                caller);
        }

        return (null, caller);
    }
}
