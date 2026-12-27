using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Api.Security;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Controllers;

/// <summary>The skill id in use and whether the host turned the channel on for this tenant.</summary>
public sealed record AlexaSkillView(string SkillId, bool ChannelOn);

/// <summary>The skill id to save; empty clears it.</summary>
public sealed record AlexaSkillRequest(string? SkillId);

/// <summary>The monthly limit in US dollars, or none, and whether the skill has agents to limit.</summary>
public sealed record AlexaSpendLimitView(decimal? MonthlyUsd, bool HasAgents);

/// <summary>The limit to save; empty removes it.</summary>
public sealed record AlexaSpendLimitRequest(decimal? MonthlyUsd);

/// <summary>Administration of the id of the tenant's Alexa skill. Answers 404 while the host keeps no module settings.</summary>
[ApiController]
[Authorize(Policy = LariPermissions.ChannelsManage)]
[DenyPersonalToken]
[RequireTenantClaim]
[Route("api/admin/alexa/skill")]
public sealed partial class AlexaSkillAdminController : ControllerBase
{
    private const string Module = "alexa";
    private const string Parameter = "SkillId";

    private IModuleConfigStore? Store => HttpContext.RequestServices.GetService<IModuleConfigStore>();

    private IConfiguration Host => HttpContext.RequestServices.GetRequiredService<IConfiguration>();

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>The skill id in use.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (Store is not { } store)
        {
            return NotFound();
        }

        var saved = await store.GetAsync(TenantId, Module, Parameter, cancellationToken);
        return Ok(View(saved?.Value));
    }

    /// <summary>Saves the skill id.</summary>
    [HttpPut]
    public async Task<IActionResult> Set([FromBody] AlexaSkillRequest request, CancellationToken cancellationToken)
    {
        if (Store is not { } store)
        {
            return NotFound();
        }

        var skillId = request.SkillId?.Trim() ?? string.Empty;
        if (skillId.Length > 0 && !SkillIdPattern().IsMatch(skillId))
        {
            return BadRequest(new { message = "The skill id starts with amzn1.ask.skill. followed by letters, numbers and dashes." });
        }

        await store.UpsertAsync(
            new ModuleConfigValue(TenantId, Module, Parameter, skillId, IsSecret: false, DateTimeOffset.UtcNow, UserId),
            cancellationToken);
        return Ok(View(skillId));
    }

    /// <summary>
    /// The monthly money limit of the Alexa agents. Without one they are not called. It is a budget of each agent, so what the
    /// agent spends outside Alexa counts too.
    /// </summary>
    [HttpGet("~/api/admin/alexa/spend-limit")]
    public async Task<IActionResult> GetSpendLimit(CancellationToken cancellationToken)
    {
        var agents = VoiceAgents();
        if (HttpContext.RequestServices.GetService<IBudgetStore>() is not { } budgets)
        {
            return NotFound();
        }

        var saved = (await budgets.ListAsync(TenantId, cancellationToken))
            .Where(budget => budget.IsActive && agents.Any(agent => budget.Id == LimitId(agent)))
            .Select(budget => (decimal?)budget.Limit)
            .Min();
        return Ok(new AlexaSpendLimitView(saved, agents.Count > 0));
    }

    /// <summary>Saves the monthly limit in US dollars of each Alexa agent; empty removes it, and the agents stop being called.</summary>
    [HttpPut("~/api/admin/alexa/spend-limit")]
    [Authorize(Policy = LariPermissions.BillingManage)]
    public async Task<IActionResult> SetSpendLimit([FromBody] AlexaSpendLimitRequest request, CancellationToken cancellationToken)
    {
        var agents = VoiceAgents();
        if (HttpContext.RequestServices.GetService<IBudgetStore>() is not { } budgets || agents.Count == 0)
        {
            return NotFound();
        }

        if (request.MonthlyUsd is < 0 or > 1_000_000)
        {
            return BadRequest(new { message = "The limit is a value from 0 to 1000000." });
        }

        foreach (var agent in agents)
        {
            if (request.MonthlyUsd is { } limit)
            {
                await budgets.UpsertAsync(
                    new LariBudget(LimitId(agent), TenantId, LimitType: BudgetLimitType.Currency, Limit: limit, AgentId: agent),
                    cancellationToken);
            }
            else
            {
                await budgets.DeleteAsync(LimitId(agent), TenantId, cancellationToken);
            }
        }

        return Ok(new AlexaSpendLimitView(request.MonthlyUsd, true));
    }

    // The agents of the skill, in the form budgets match them; none for a tenant the skill does not serve.
    private List<string> VoiceAgents()
        => !string.Equals(Host["Modules:alexa:TenantId"]?.Trim(), TenantId, StringComparison.Ordinal)
            ? []
            : new[] { Host["Modules:alexa:RouterAgentId"], Host["Modules:alexa:VisitorAgentId"] }
                .Select(value => Guid.TryParse(value, out var id) ? id.ToString() : null)
                .OfType<string>()
                .Distinct()
                .ToList();

    private Guid LimitId(string agent)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes($"alexa-voice-limit|{TenantId}|{agent}"))[..16]);

    private AlexaSkillView View(string? saved)
    {
        var ownTenant = string.Equals(Host["Modules:alexa:TenantId"]?.Trim(), TenantId, StringComparison.Ordinal);
        var skillId = !string.IsNullOrWhiteSpace(saved)
            ? saved
            : ownTenant ? Host["Modules:alexa:SkillId"]?.Trim() ?? string.Empty : string.Empty;
        return new(skillId, ownTenant && bool.TryParse(Host["Modules:alexa:Enabled"], out var enabled) && enabled);
    }

    [GeneratedRegex(@"^amzn1\.ask\.skill\.[0-9A-Za-z-]{1,64}\z")]
    private static partial Regex SkillIdPattern();
}
