using Lari.AI.Api.Security;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The approvals inbox: a read-only, cross-run view of the tool calls that wait for a human decision and of the decisions already
/// taken. It adds no decision path: the screen decides through <c>POST /api/lari/runs/{runId}/approvals/{toolCallId}/approve|reject</c>
/// (<see cref="ApprovalsController"/>), the same calls the chat and the run trace make, so a decision here has exactly the effect it
/// has there (the run continues in the background, the audit entry names the deciding user). Access follows that controller: an
/// administrator sees every run of the tenant, any other user the runs they own. The arguments of a call are shown as a short
/// summary in which values of sensitive-looking fields are masked and long values are cut.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/approvals")]
public sealed class ApprovalsInboxController(
    IRunStore runStore,
    IAgentRegistry agentRegistry,
    IAgentRunEventStore? eventStore = null,
    IToolRegistry? toolRegistry = null,
    ICliApprovalStore? cliApprovals = null,
    ISecurityAuditStore? audit = null) : ControllerBase
{
    private const string CliApprovalAuditIdentifier = "cli-approval";
    internal const int MaxPendingScan = 500;
    internal const int MaxHistoryScan = 200;
    private const int MaxPageSize = 100;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private bool SeesAllRuns => LariAuthorization.Has(User, LariPermissions.RunsManageAll);

    /// <summary>Runs of the caller's scope that are waiting for an approval decision.</summary>
    [HttpGet("pending")]
    public async Task<IActionResult> Pending(
        [FromQuery] Guid? agentId,
        [FromQuery] string? tool,
        [FromQuery] string? risk,
        [FromQuery] int limit = 25,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxPageSize) return BadRequest(new { message = $"limit must be between 1 and {MaxPageSize}." });
        if (offset < 0) return BadRequest(new { message = "offset cannot be negative." });
        ToolRisk? riskFilter = null;
        if (!string.IsNullOrWhiteSpace(risk))
        {
            if (!Enum.TryParse<ToolRisk>(risk, ignoreCase: true, out var parsedRisk)) return BadRequest(new { message = "Unknown risk." });
            riskFilter = parsedRisk;
        }

        if (string.IsNullOrWhiteSpace(UserId) && !SeesAllRuns) return Forbid();
        var runs = await runStore.ListByStateAsync(
            TenantId, AgentRunState.WaitingForApproval, SeesAllRuns ? null : UserId, MaxPendingScan, 0, cancellationToken);

        var agentNames = new Dictionary<Guid, string>();
        var cliSummaries = cliApprovals is null
            ? []
            : (await cliApprovals.ListAsync(TenantId, SeesAllRuns ? null : UserId, cancellationToken)).ToDictionary(record => record.Id);
        var mayApprovePrivileged = PrivilegedApprovalPolicy.MayApprovePrivileged(User);
        var items = new List<PendingApproval>();
        foreach (var run in runs)
        {
            // A call that was already decided keeps its checkpoint until the resume picks it up: it is no longer waiting.
            if (run.ToolCallCheckpoint is not { WaitingForApprovalCallId: { } callId, ApprovalGranted: null } checkpoint) continue;
            var call = checkpoint.Calls.FirstOrDefault(c => string.Equals(c.CallId, callId, StringComparison.Ordinal));
            var toolName = call?.ToolName ?? string.Empty;
            var isCli = checkpoint.CliApprovalId is not null;
            CliApprovalRecord? cliRecord = null;
            if (checkpoint.CliApprovalId is { } cliId) cliSummaries.TryGetValue(cliId, out cliRecord);

            var toolRisk = await RiskOfAsync(toolName, isCli, run.TenantId, cancellationToken);
            var privileged = await PrivilegedApprovalPolicy.IsPrivilegedCallAsync(toolRegistry, run, callId, cancellationToken);
            if (agentId is { } wantedAgent && run.AgentId.Value != wantedAgent) continue;
            if (!string.IsNullOrWhiteSpace(tool) && !toolName.Contains(tool.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (riskFilter is { } wantedRisk && toolRisk != wantedRisk) continue;

            items.Add(new PendingApproval(
                run.Id.Value,
                run.RootRunId?.Value,
                string.IsNullOrWhiteSpace(run.SessionId) ? null : run.SessionId,
                run.AgentId.Value,
                await AgentNameAsync(run, agentNames, cancellationToken),
                callId,
                toolName,
                toolRisk?.ToString(),
                isCli ? "cli" : "tool",
                isCli ? cliRecord?.Summary : SummarizeArguments(call?.ArgumentsJson),
                run.UserId,
                checkpoint.CreatedAt ?? run.CreatedAt,
                cliRecord?.ExpiresAt,
                privileged,
                // The runtime refuses a privileged call decided by the user who started the run (409), so the DTO says so up front.
                !privileged || (mayApprovePrivileged && !string.Equals(UserId, run.UserId, StringComparison.OrdinalIgnoreCase))));
        }

        var ordered = items.OrderBy(item => item.RequestedAt).ToList();
        return Ok(new
        {
            total = ordered.Count,
            truncated = runs.Count >= MaxPendingScan,
            items = ordered.Skip(offset).Take(limit),
            limit,
            offset
        });
    }

    /// <summary>
    /// Decisions already taken, newest first, read from the security audit trail (the record of who decided). An administrator sees
    /// every decision of the tenant, any other user their own. The trail window is the newest <see cref="MaxHistoryScan"/> decisions.
    /// </summary>
    [HttpGet("history")]
    public async Task<IActionResult> History(
        [FromQuery] string? decision,
        [FromQuery] Guid? agentId,
        [FromQuery] string? tool,
        [FromQuery] string? decidedBy,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int limit = 25,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxPageSize) return BadRequest(new { message = $"limit must be between 1 and {MaxPageSize}." });
        if (offset < 0) return BadRequest(new { message = "offset cannot be negative." });
        SecurityAuditAction? wantedAction = null;
        if (!string.IsNullOrWhiteSpace(decision))
        {
            wantedAction = decision.Trim().ToLowerInvariant() switch
            {
                "approved" => SecurityAuditAction.ToolApprovalGranted,
                "rejected" => SecurityAuditAction.ToolApprovalRejected,
                _ => null
            };
            if (wantedAction is null) return BadRequest(new { message = "decision must be 'approved' or 'rejected'." });
        }

        if (audit is null) return Ok(new { total = 0, items = Array.Empty<object>(), limit, offset, truncated = false });
        if (string.IsNullOrWhiteSpace(UserId) && !SeesAllRuns) return Forbid();

        // Members see their own decisions only; an administrator may narrow to one decider.
        var decider = SeesAllRuns ? (string.IsNullOrWhiteSpace(decidedBy) ? null : decidedBy.Trim()) : UserId;
        var window = await audit.ListAsync(TenantId, decider, MaxHistoryScan * 4, cancellationToken);
        var decisions = window
            .Where(entry => entry.Action is SecurityAuditAction.ToolApprovalGranted or SecurityAuditAction.ToolApprovalRejected)
            .Where(entry => wantedAction is null || entry.Action == wantedAction)
            .Where(entry => from is null || entry.Timestamp >= from)
            .Where(entry => to is null || entry.Timestamp <= to)
            // CliApprovalsController audits a decision made on an approval with no waiting run under the approval id: no run to show.
            .Where(entry => entry.Identifier != CliApprovalAuditIdentifier)
            .Where(entry => ToolApprovalAudit.TryParseDetail(entry.Detail, out _, out _))
            // The tool is recorded in the entry, so this filter needs no run lookup.
            .Where(entry => string.IsNullOrWhiteSpace(tool)
                || (ToolApprovalAudit.TryParseDetail(entry.Detail, out _, out _, out var recordedTool, out _)
                    && (recordedTool ?? string.Empty).Contains(tool.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(entry => entry.Timestamp)
            .Take(MaxHistoryScan)
            .ToList();

        var needsEnrichmentToFilter = agentId is not null;
        var agentNames = new Dictionary<Guid, string>();
        var runCache = new Dictionary<Guid, AgentRun?>();
        var requestCache = new Dictionary<(Guid, string), ApprovalRequestFacts?>();

        async Task<DecidedApproval> BuildAsync(SecurityAuditEntry entry)
        {
            ToolApprovalAudit.TryParseDetail(entry.Detail, out var runId, out var reason, out var recordedTool, out var recordedRisk);
            if (!runCache.TryGetValue(runId, out var run))
            {
                run = await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken);
                runCache[runId] = run;
            }

            var key = (runId, entry.Identifier);
            if (!requestCache.TryGetValue(key, out var facts))
            {
                facts = run is null ? null : await RequestFactsAsync(run, entry.Identifier, cancellationToken);
                requestCache[key] = facts;
            }

            return new DecidedApproval(
                runId,
                run?.SessionId,
                run?.AgentId.Value,
                run is null ? null : await AgentNameAsync(run, agentNames, cancellationToken),
                entry.Identifier,
                // The tool and the risk are the ones the decision recorded: they stay when the run and its events are gone.
                recordedTool,
                recordedRisk?.ToString(),
                facts?.Summary,
                run?.UserId,
                entry.Action == SecurityAuditAction.ToolApprovalGranted ? "approved" : "rejected",
                entry.UserId,
                entry.Timestamp,
                reason);
        }

        List<DecidedApproval> page;
        int total;
        if (needsEnrichmentToFilter)
        {
            var all = new List<DecidedApproval>();
            foreach (var entry in decisions) all.Add(await BuildAsync(entry));
            var filtered = all
                .Where(item => agentId is null || item.AgentId == agentId)
                .ToList();
            total = filtered.Count;
            page = filtered.Skip(offset).Take(limit).ToList();
        }
        else
        {
            total = decisions.Count;
            page = [];
            foreach (var entry in decisions.Skip(offset).Take(limit)) page.Add(await BuildAsync(entry));
        }

        return Ok(new { total, truncated = decisions.Count >= MaxHistoryScan, items = page, limit, offset });
    }

    private ValueTask<ToolRisk?> RiskOfAsync(string toolName, bool isCli, string tenantId, CancellationToken cancellationToken)
        => ToolApprovalAudit.RiskOfAsync(toolRegistry, toolName, isCli, tenantId, cancellationToken);

    private async ValueTask<string> AgentNameAsync(AgentRun run, Dictionary<Guid, string> cache, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(run.AgentId.Value, out var name)) return name;
        var agent = await agentRegistry.GetAsync(run.AgentId, run.TenantId, cancellationToken: cancellationToken);
        return cache[run.AgentId.Value] = agent?.Name ?? string.Empty;
    }

    private sealed record ApprovalRequestFacts(string? Summary);

    /// <summary>The argument summary of a decided call, read from the run's <c>ApprovalRequested</c> event (the tool and the risk come from the audit entry).</summary>
    private async ValueTask<ApprovalRequestFacts?> RequestFactsAsync(AgentRun run, string toolCallId, CancellationToken cancellationToken)
    {
        if (eventStore is null) return null;
        var events = await eventStore.GetByRunAsync(run.RootRunId ?? run.Id, 0, cancellationToken);
        foreach (var runEvent in events.Where(e => e.Type == AgentRunEventType.ApprovalRequested && e.Data is not null))
        {
            JsonElement data;
            try { data = JsonSerializer.SerializeToElement(runEvent.Data); }
            catch (NotSupportedException) { continue; }
            if (data.ValueKind != JsonValueKind.Object) continue;
            if (!TryGetString(data, "toolCallId", out var id) || !string.Equals(id, toolCallId, StringComparison.Ordinal)) continue;
            string? summary = null;
            if (TryGetString(data, "summary", out var cliSummary)) summary = cliSummary;
            else if (TryGetProperty(data, "arguments", out var args)) summary = SummarizeArguments(args.ValueKind == JsonValueKind.String ? args.GetString() : args.GetRawText());
            return new ApprovalRequestFacts(summary);
        }

        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        }

        value = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!TryGetProperty(element, name, out var found) || found.ValueKind != JsonValueKind.String) return false;
        value = found.GetString();
        return true;
    }

    internal const int MaxSummaryLength = SensitiveText.DefaultMaxSummaryLength;

    /// <summary>The shared one-line argument summary (see <see cref="SensitiveText.SummarizeArguments"/>).</summary>
    internal static string? SummarizeArguments(string? argumentsJson) => SensitiveText.SummarizeArguments(argumentsJson, MaxSummaryLength);

    private sealed record PendingApproval(
        Guid RunId,
        Guid? RootRunId,
        string? SessionId,
        Guid AgentId,
        string AgentName,
        string ToolCallId,
        string ToolName,
        string? Risk,
        string Kind,
        string? ArgumentsSummary,
        string RequestedBy,
        DateTimeOffset RequestedAt,
        DateTimeOffset? ExpiresAt,
        bool RequiresPrivilege,
        bool CanApprove);

    private sealed record DecidedApproval(
        Guid RunId,
        string? SessionId,
        Guid? AgentId,
        string? AgentName,
        string ToolCallId,
        string? ToolName,
        string? Risk,
        string? ArgumentsSummary,
        string? RequestedBy,
        string Decision,
        string? DecidedBy,
        DateTimeOffset DecidedAt,
        string? Reason);
}
