using Lari.AI.Api.Security;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web.RunHistory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The run history across the users of the tenant, for the Administration, Governance, Runs screen. It needs the permission
/// <c>lari.runs.read_all</c> (granted to the tenant administrator and to the first administrator at registration; an install created before the
/// permission existed has to grant it, there is no backfill): a caller without it gets 403 whatever their role. The filters are those of
/// <c>GET /api/lari/runs</c> plus <c>userId</c>, the rows carry the owner, and it never crosses tenants (the tenant is the caller's, never taken
/// from the request). Every list request writes one security audit entry (who, which filters were set, how many runs came back, never the runs).
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.RunsReadAll)]
[RequireTenantClaim]
[Route("api/admin/runs")]
public sealed class AdminRunsController : ControllerBase
{
    private const int DefaultChoicesWindowDays = 30;

    private readonly RunHistoryService _history;
    private readonly ISecurityAuditStore? _audit;
    private readonly IEnumerable<IApprovalAccessCheck>? _accessChecks;
    private readonly IAgentRunEventStore? _events;
    private readonly IEnumerable<ICompanyViewRestriction>? _restrictions;

    /// <summary>Builds the controller and the <see cref="RunHistoryService"/> it delegates the queries to.</summary>
    /// <param name="runStore">Source of the run records.</param>
    /// <param name="agentRegistry">Resolves agent names and ids for the rows and the agent filter choices.</param>
    /// <param name="userAccess">Optional store used to resolve the owner of each run; without it the owner is not enriched.</param>
    /// <param name="usageLedger">Optional ledger used to attach embedding usage to the runs.</param>
    /// <param name="audit">Optional security audit store; without it list requests are not audited.</param>
    /// <param name="dataProtection">Optional data protection provider for the paging cursor protector (the protector's own fallback applies when <c>null</c>).</param>
    /// <param name="accessChecks">Host rules about whose data another person's run may be read by.</param>
    /// <param name="eventStore">The run history the host rules read the tool calls from; without it a restricted reader is shown less.</param>
    /// <param name="restrictions">Host rules about who sees only their own part of the company; such a reader is listed their own runs.</param>
    public AdminRunsController(
        IRunStore runStore,
        IAgentRegistry agentRegistry,
        IUserAccessStore? userAccess = null,
        IEmbeddingUsageStore? usageLedger = null,
        ISecurityAuditStore? audit = null,
        IDataProtectionProvider? dataProtection = null,
        IEnumerable<IApprovalAccessCheck>? accessChecks = null,
        IAgentRunEventStore? eventStore = null,
        IEnumerable<ICompanyViewRestriction>? restrictions = null)
    {
        _restrictions = restrictions;
        _accessChecks = accessChecks;
        _events = eventStore;
        _history = new RunHistoryService(runStore, agentRegistry, new RunCursorProtector(dataProtection), userAccess, usageLedger);
        _audit = audit;
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private bool MayReadAll => User.HasClaim(LariClaimTypes.Permission, LariPermissions.RunsReadAll);

    private IActionResult MissingPermission()
        => StatusCode(StatusCodes.Status403Forbidden, new
        {
            code = "permission_required",
            message = $"Listing the runs of other users needs the permission {LariPermissions.RunsReadAll}."
        });

    /// <summary>Lists the runs of the tenant, every user, newest first (see <c>GET /api/lari/runs</c> for the filters; <c>userId</c> narrows to one user).</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] RunHistoryFilters filters, CancellationToken cancellationToken)
    {
        if (!MayReadAll) return MissingPermission();

        // A reader limited to a part of the company is listed their own runs only, whatever user they ask for.
        var reader = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var ownOnly = await OwnRunsOnlyAsync(cancellationToken);
        if (ownOnly && string.IsNullOrWhiteSpace(reader)) return Forbid();

        var (query, error) = _history.BuildQuery(filters, TenantId, ownerUserId: ownOnly ? reader : null, mayChooseOwner: true);
        if (error is not null) return error.ToResult();

        // A reader whose scope is restricted is shown only the runs inside it, and no total.
        var restricted = !ownOnly && !await MayReadEverythingAsync(cancellationToken);
        var (body, returned) = await _history.ListAsync(query!, cancellationToken,
            restricted ? run => ApproverAccess.MayShowRunAsync(_accessChecks, User, run, _events, cancellationToken) : null);
        await RecordAsync(filters, returned, cancellationToken);
        return Ok(body);
    }

    /// <summary>
    /// The choices that fill the filter controls in one call: the agents (id, current or stored name, deleted flag, run count) and the users
    /// (id, name, deleted flag, run count) seen in the window (<c>from</c> and <c>to</c>, the last 30 days by default), the top 100 of each by run
    /// count with <c>truncated</c> when more exist, and the run states. <c>q</c> narrows the agents and users by name prefix for the type-ahead boxes.
    /// </summary>
    [HttpGet("filters")]
    public async Task<IActionResult> Filters(
        [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? q, CancellationToken cancellationToken)
    {
        if (!MayReadAll) return MissingPermission();
        if (from is { } start && to is { } end && start >= end)
        {
            return BadRequest(new { code = "invalid_period", message = "The start of the period must be before its end." });
        }

        if (q is { Length: > 100 })
        {
            return BadRequest(new { code = "invalid_text", message = "The search text must be at most 100 characters." });
        }

        // The choices carry run counts over every scope, which cannot be narrowed: a restricted reader gets none.
        if (await OwnRunsOnlyAsync(cancellationToken) || !await MayReadEverythingAsync(cancellationToken))
        {
            return Ok(new { agents = Array.Empty<object>(), users = Array.Empty<object>(), states = Enum.GetNames<AgentRunState>(), truncated = false });
        }

        var window = from ?? DateTimeOffset.UtcNow.AddDays(-DefaultChoicesWindowDays);
        return Ok(await _history.FilterChoicesAsync(TenantId, window, to, q, cancellationToken));
    }

    private ValueTask<bool> OwnRunsOnlyAsync(CancellationToken cancellationToken)
        => CompanyViewRestriction.AppliesAsync(_restrictions, TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken);

    private ValueTask<bool> MayReadEverythingAsync(CancellationToken cancellationToken)
        => ApprovalAccess.MayReadUnknownWorkAsync(_accessChecks, TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), owner: null,
            brandId: null, PermissionCeilings.FromPrincipal(User), cancellationToken);

    /// <summary>One entry per list request. An audit store that fails fails the request: reading other users' runs is not allowed to go unrecorded.</summary>
    private async Task RecordAsync(RunHistoryFilters filters, int returned, CancellationToken cancellationToken)
    {
        if (_audit is null) return;
        await _audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                TenantId,
                User.FindFirstValue(ClaimTypes.NameIdentifier),
                "runs-history",
                SecurityAuditAction.RunHistoryListed,
                JsonSerializer.Serialize(new { filters = RunHistoryService.SetFilterNames(filters), returned }),
                DateTimeOffset.UtcNow),
            cancellationToken);
    }
}
