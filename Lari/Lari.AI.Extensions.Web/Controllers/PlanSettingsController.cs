using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The work plan limits and approval mode of the caller's organization (<c>lari.plans.settings</c>). Every value is checked against its
/// range and the installation's ceiling; only an administrator turns approval off.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.PlansSettings)]
[RequireTenantClaim]
[Route("api/lari/settings/plans")]
public sealed class PlanSettingsController(
    ILogger<PlanSettingsController> logger,
    IPlanSettingsStore? store = null,
    PlanOptions? options = null,
    ISecurityAuditStore? audit = null,
    IEnumerable<IAdvisorModelRules>? advisorRules = null) : ControllerBase
{
    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId)!;
    private PlanOptions Options => options ?? new PlanOptions();

    /// <summary>What applies to the organization now.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        return Ok(ToResponse(PlanSettings.Effective(TenantId, await store.GetAsync(TenantId, cancellationToken), Options)));
    }

    /// <summary>Saves the settings for new plans; 409 carries the current version.</summary>
    [HttpPut]
    public async Task<IActionResult> Put([FromBody] SavePlanSettingsRequest request, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        if (request.Defaults is null) return Invalid("invalid_limits", "The limits are required.");
        if (request.Defaults.Problems() is { Count: > 0 } outOfRange)
        {
            var problems = outOfRange.Select(message => new PlanProblem("invalid_limits", message)).ToArray();
            return UnprocessableEntity(new { code = "invalid_limits", message = outOfRange[0], problems });
        }
        if (request.Defaults.CappedBy(Options.Ceiling) != request.Defaults)
        {
            return Invalid("above_ceiling", "A limit is above what the installation allows.");
        }

        if (request.Defaults.AdvisorModel is { } advisor && advisorRules?.Any() == true && !advisorRules.Any(rules => rules.CanAdvise(advisor, null)))
        {
            return Invalid("invalid_advisor", $"{advisor} cannot be used as an advisor.");
        }

        if (!Enum.IsDefined(request.ApprovalMode)) return Invalid("invalid_approval_mode", "Unknown approval mode.");

        var current = await store.GetAsync(TenantId, cancellationToken);
        if (request.ApprovalMode == PlanApprovalMode.Never && current?.ApprovalMode != PlanApprovalMode.Never
            && !User.IsInRole(LariRoles.Administrator))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new { code = "administrator_required", message = "Only an administrator turns plan approval off." });
        }

        var saved = await store.TrySaveAsync(new PlanSettings(TenantId, request.Defaults, request.ApprovalMode, request.Version), cancellationToken);
        if (saved is null)
        {
            var latest = await store.GetAsync(TenantId, cancellationToken);
            return Conflict(new { code = "version_conflict", message = "The settings changed; read them again.", currentVersion = latest?.Version ?? 0 });
        }

        logger.LogInformation(
            "User {UserId} saved the plan settings of tenant {TenantId}: approval {ApprovalMode}, cost limit {MaxPlanCostUsd} USD, version {Version}.",
            User.FindFirstValue(ClaimTypes.NameIdentifier), TenantId, saved.ApprovalMode, saved.Defaults.MaxPlanCostUsd, saved.Version);
        if (audit is not null)
        {
            // The settings are stored: the entry is written even when the caller goes away.
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), "plan-settings",
                    SecurityAuditAction.PlanSettingsChanged,
                    JsonSerializer.Serialize(new { approvalMode = saved.ApprovalMode.ToString(), defaults = saved.Defaults, version = saved.Version }),
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        }

        return Ok(ToResponse(saved));
    }

    private PlanSettingsResponse ToResponse(PlanSettings settings)
        => new(settings.Defaults, settings.ApprovalMode, settings.Version, Options.Ceiling);

    private ObjectResult NotEnabled()
        => StatusCode(StatusCodes.Status501NotImplemented, new { code = "plans_not_enabled", message = "Work plans are not enabled on this server." });

    private UnprocessableEntityObjectResult Invalid(string code, string message)
        => UnprocessableEntity(new { code, message, problems = new[] { new PlanProblem(code, message) } });
}
