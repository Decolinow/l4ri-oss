using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Api.Security;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.ChannelApprovals;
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
/// administrator sees every run of the tenant, any other user the runs they own. The arguments of a pending call come twice:
/// as a short summary (<c>argumentsSummary</c>) and as the redacted arguments object (<c>arguments</c>, see <see cref="ApprovalArguments"/>),
/// which only the callers of this scope get and which a tool can switch off with <see cref="ToolDescriptor.HideApprovalArguments"/>.
/// Decided calls keep the summary only.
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
    ISecurityAuditStore? audit = null,
    IUserAccessStore? users = null,
    IChannelApprovalPromptStore? prompts = null,
    IEnumerable<IApprovalChangeSource>? changeSources = null,
    IEnumerable<IApprovalPreviewSource>? previewSources = null,
    IEnumerable<IApprovalAccessCheck>? accessChecks = null,
    IPermissionCatalog? permissionCatalog = null) : ControllerBase
{
    private const string CliApprovalAuditIdentifier = "cli-approval";
    internal const int MaxPendingScan = 500;
    internal const int MaxHistoryScan = 1000;
    private const int MaxPageSize = 100;
    // A deeper page costs the store a scan of everything skipped.
    private const int MaxOffset = 10_000;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private bool SeesAllRuns => LariAuthorization.Has(User, LariPermissions.RunsManageAll);

    /// <summary>Whether the caller may approve their own privileged calls with an authenticator code, being the only one who could.</summary>
    [HttpGet("sole-approver")]
    public async Task<IActionResult> SoleApprover(CancellationToken cancellationToken)
        => Ok(new
        {
            canSelfApproveWithCode = PrivilegedApprovalPolicy.MayApprovePrivileged(User)
                && !User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken)
                && PermissionCeilings.FromPrincipal(User) is null
                && SoleApproverStepUp.TryCreate(HttpContext.RequestServices) is { } stepUp
                && await stepUp.IsSoleApproverAsync(TenantId, UserId, cancellationToken)
        });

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
        if (offset is < 0 or > MaxOffset) return BadRequest(new { message = $"offset must be between 0 and {MaxOffset}." });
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
        // Answered once, and only when a request of the caller's own needs it.
        bool? soleApprover = null;
        async ValueTask<bool> IsSoleApproverAsync()
            => soleApprover ??= !User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken)
                && SoleApproverStepUp.TryCreate(HttpContext.RequestServices) is { } stepUp
                && await stepUp.IsSoleApproverAsync(TenantId, UserId, cancellationToken);
        foreach (var run in runs)
        {
            // A call that was already decided keeps its checkpoint until the resume picks it up: it is no longer waiting.
            if (run.ToolCallCheckpoint is not { WaitingForApprovalCallId: { } callId, ApprovalGranted: null } checkpoint) continue;
            var call = checkpoint.Calls.FirstOrDefault(c => string.Equals(c.CallId, callId, StringComparison.Ordinal));
            var toolName = call?.ToolName ?? string.Empty;
            // What the caller's brand or company access does not reach is not listed, counted or summarised.
            if (!await ApproverAccess.MayShowCallAsync(accessChecks, User, run, callId, cancellationToken)) continue;
            var isCli = checkpoint.CliApprovalId is not null;
            CliApprovalRecord? cliRecord = null;
            if (checkpoint.CliApprovalId is { } cliId) cliSummaries.TryGetValue(cliId, out cliRecord);

            var toolRisk = await RiskOfAsync(toolName, isCli, run.TenantId, cancellationToken);
            var privileged = await PrivilegedApprovalPolicy.IsPrivilegedCallAsync(toolRegistry, run, callId, cancellationToken);
            if (agentId is { } wantedAgent && run.AgentId.Value != wantedAgent) continue;
            if (!string.IsNullOrWhiteSpace(tool) && !toolName.Contains(tool.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (riskFilter is { } wantedRisk && toolRisk != wantedRisk) continue;

            var mayDecide = isCli || await ApproverAccess.MayDecideAsync(toolRegistry, User, run.UserId, toolName, run.TenantId, cancellationToken, permissionCatalog);
            var shownArguments = isCli || !mayDecide ? null : await ArgumentsForApproverAsync(toolName, call?.ArgumentsJson, run.TenantId, cancellationToken);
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
                isCli ? cliRecord?.Summary : mayDecide ? SummarizeArguments(call?.ArgumentsJson) : null,
                run.UserId,
                checkpoint.CreatedAt ?? run.CreatedAt,
                cliRecord?.ExpiresAt ?? ExpiryOf(checkpoint.CreatedAt),
                privileged,
                // The runtime refuses an approval of a privileged call by the user who started the run (409), so the DTO says so up front.
                mayDecide && (!privileged || (mayApprovePrivileged && !string.Equals(UserId, run.UserId, StringComparison.OrdinalIgnoreCase))),
                isCli || toolRegistry is null
                    ? null
                    : (await toolRegistry.GetDescriptorAsync(toolName, run.TenantId, cancellationToken))?.ApprovalRequirement)
            {
                RequestedByName = run.UserName,
                BrandId = run.BrandId ?? checkpoint.BrandId,
                MissingAccess = !mayDecide,
                RequiresAnotherPerson = privileged && mayApprovePrivileged && string.Equals(UserId, run.UserId, StringComparison.OrdinalIgnoreCase),
                CanSelfApproveWithCode = privileged && mayApprovePrivileged && string.Equals(UserId, run.UserId, StringComparison.OrdinalIgnoreCase)
                    && await IsSoleApproverAsync(),
                Arguments = shownArguments?.Value,
                ArgumentsTruncated = shownArguments?.Truncated ?? false,
                ArgumentsTruncatedFields = shownArguments?.TruncatedFields ?? [],
                Request = mayDecide ? await ApprovalOrigin.ReadAsync(runStore, run, cancellationToken) : null,
                // A tool that hides its arguments hides what they change too.
                Changes = shownArguments is null || call is null
                    ? null
                    : await ApprovalChanges.ReadAsync(changeSources, new ToolInvocationContext(callId, toolName, call.ArgumentsJson, run.Id, run.TenantId)
                    {
                        UserId = UserId,
                        BrandId = run.BrandId,
                        PermissionCeiling = PermissionCeilings.FromPrincipal(User)
                    }, cancellationToken),
                Preview = shownArguments is null || call is null
                    ? null
                    : await ApprovalPreviews.ReadAsync(previewSources, new ApprovalPreviewRequest(
                        new ToolInvocationContext(callId, toolName, call.ArgumentsJson, run.Id, run.TenantId)
                        {
                            UserId = UserId,
                            BrandId = run.BrandId,
                            PermissionCeiling = PermissionCeilings.FromPrincipal(User)
                        }, run.UserId), cancellationToken)
            });
            var added = items[^1];
            added.PreviewUnavailable = added.Preview is null && ApprovalPreviews.Handles(previewSources, toolName);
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
        if (offset is < 0 or > MaxOffset) return BadRequest(new { message = $"offset must be between 0 and {MaxOffset}." });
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
        // Same scope as the pending list, applied before anything is counted or paged.
        var scanned = decisions.Count;
        if (accessChecks?.Any() == true) decisions = await ShownAsync(decisions, cancellationToken);
        if (toolRegistry is not null) decisions = await WithinPermissionsAsync(decisions, cancellationToken);

        var needsEnrichmentToFilter = agentId is not null;
        var agentNames = new Dictionary<Guid, string>();
        var runCache = new Dictionary<Guid, AgentRun?>();
        var requestCache = new Dictionary<(Guid, string), ApprovalRequestFacts?>();
        var deciderNames = new Dictionary<string, string?>(StringComparer.Ordinal);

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

            string? deciderName = null;
            if (users is not null && !string.IsNullOrWhiteSpace(entry.UserId) && !deciderNames.TryGetValue(entry.UserId, out deciderName))
            {
                var decider = (await users.GetByIdAsync(TenantId, entry.UserId, cancellationToken))?.Profile;
                deciderNames[entry.UserId] = deciderName = string.IsNullOrWhiteSpace(decider?.DisplayName) ? decider?.Email : decider.DisplayName;
            }

            // A prompt with no outbound message was never delivered.
            var sent = prompts is null
                ? null
                : (await prompts.ListByCallAsync(TenantId, runId, entry.Identifier, cancellationToken))
                    .LastOrDefault(prompt => prompt.OutboundMessageId is not null)?.Channel;

            return new DecidedApproval(
                runId,
                run?.SessionId,
                run?.AgentId.Value,
                run is null ? null : await AgentNameAsync(run, agentNames, cancellationToken),
                entry.Identifier,
                // The tool and the risk are the ones the decision recorded: they stay when the run and its events are gone.
                recordedTool,
                recordedRisk?.ToString(),
                facts?.Summary is { } summary && await MaySummarizeAsync(run!, recordedTool, facts.IsCli, cancellationToken) ? summary : null,
                run?.UserId,
                entry.Action == SecurityAuditAction.ToolApprovalGranted ? "approved" : "rejected",
                entry.UserId,
                entry.Timestamp,
                reason,
                deciderName ?? entry.ActorName,
                ToolApprovalAudit.ChannelOf(entry.Detail),
                sent)
            {
                RequestedByName = run?.UserName
            };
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

        return Ok(new { total, truncated = scanned >= MaxHistoryScan, items = page, limit, offset });
    }

    private async Task<List<SecurityAuditEntry>> ShownAsync(List<SecurityAuditEntry> decisions, CancellationToken cancellationToken)
    {
        var shown = new List<SecurityAuditEntry>(decisions.Count);
        var runs = new Dictionary<Guid, AgentRun?>();
        var events = new Dictionary<Guid, IReadOnlyList<AgentRunEvent>>();
        foreach (var entry in decisions)
        {
            ToolApprovalAudit.TryParseDetail(entry.Detail, out var runId, out _, out var recordedTool, out _);
            if (!runs.TryGetValue(runId, out var run)) runs[runId] = run = await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken);
            var call = run?.ToolCallCheckpoint?.Calls.FirstOrDefault(c => string.Equals(c.CallId, entry.Identifier, StringComparison.Ordinal));
            var arguments = call?.ArgumentsJson;
            if (arguments is null && run is not null && eventStore is not null)
            {
                var root = run.RootRunId ?? run.Id;
                if (!events.TryGetValue(root.Value, out var recorded))
                    events[root.Value] = recorded = await eventStore.GetByRunAsync(run.TenantId, root, 0, cancellationToken);
                arguments = RecordedArguments(recorded, entry.Identifier);
            }

            if (await ApproverAccess.MayShowAsync(accessChecks, User, TenantId, new AgentRunId(runId), run, entry.Identifier,
                call?.ToolName ?? recordedTool ?? string.Empty, arguments, run?.UserId, cancellationToken))
            {
                shown.Add(entry);
            }
        }

        return shown;
    }

    // A decision names the tool and holds what the decider wrote: another person's is listed only to who holds what the tool asks.
    // A decision whose run is gone has no known requester and is read the same way.
    private async Task<List<SecurityAuditEntry>> WithinPermissionsAsync(List<SecurityAuditEntry> decisions, CancellationToken cancellationToken)
    {
        var shown = new List<SecurityAuditEntry>(decisions.Count);
        var holds = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in decisions)
        {
            ToolApprovalAudit.TryParseDetail(entry.Detail, out var runId, out _, out var tool, out _);
            if (string.IsNullOrEmpty(tool) || string.Equals(entry.UserId, UserId, StringComparison.OrdinalIgnoreCase))
            {
                shown.Add(entry);
                continue;
            }

            if (!holds.TryGetValue(tool, out var may))
                holds[tool] = may = await ApproverAccess.MayDecideAsync(toolRegistry, User, null, tool, TenantId, cancellationToken, permissionCatalog);
            if (may || (await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken)) is { } run
                && string.Equals(run.UserId, UserId, StringComparison.OrdinalIgnoreCase))
            {
                shown.Add(entry);
            }
        }

        return shown;
    }

    private static string? RecordedArguments(IReadOnlyList<AgentRunEvent> events, string toolCallId)
        => RecordedCall(events, toolCallId)?.Arguments;

    /// <summary>The tool and the arguments shown for a call that asked for approval; null when the run holds no such call.</summary>
    internal static (string ToolName, string Arguments)? RecordedCall(IReadOnlyList<AgentRunEvent> events, string toolCallId)
    {
        foreach (var runEvent in events.Where(e => e.Type == AgentRunEventType.ApprovalRequested && e.Data is not null))
        {
            JsonElement data;
            try { data = JsonSerializer.SerializeToElement(runEvent.Data); }
            catch (NotSupportedException) { continue; }
            if (data.ValueKind == JsonValueKind.Object && TryGetString(data, "toolCallId", out var id)
                && string.Equals(id, toolCallId, StringComparison.Ordinal) && TryGetProperty(data, "arguments", out var args))
            {
                var arguments = args.ValueKind switch { JsonValueKind.String => args.GetString(), JsonValueKind.Object => args.GetRawText(), _ => null };
                return arguments is null ? null : (TryGetString(data, "toolName", out var toolName) ? toolName ?? string.Empty : string.Empty, arguments);
            }
        }

        return null;
    }

    // The caller is already inside the scope of the pending list (own runs, or every run of the tenant for an administrator), so it may
    // decide the call and see what it would run. A tool that opts out, or one the registry no longer resolves, shows no arguments.
    /// <summary>When a paused call stops taking a decision; null when approvals never expire.</summary>
    private DateTimeOffset? ExpiryOf(DateTimeOffset? pausedAt)
        => pausedAt is { } at
            && HttpContext?.RequestServices?.GetService(typeof(ToolApprovalOptions)) is ToolApprovalOptions { TimeoutMinutes: > 0 } options
                ? at + options.Timeout
                : null;

    private async ValueTask<RedactedArguments?> ArgumentsForApproverAsync(string toolName, string? argumentsJson, string tenantId, CancellationToken cancellationToken)
    {
        if (toolRegistry is not null)
        {
            var descriptor = await toolRegistry.GetDescriptorAsync(toolName, tenantId, cancellationToken);
            if (descriptor is null || descriptor.HideApprovalArguments) return null;
        }

        return ApprovalArguments.Redact(argumentsJson);
    }

    private ValueTask<ToolRisk?> RiskOfAsync(string toolName, bool isCli, string tenantId, CancellationToken cancellationToken)
        => ToolApprovalAudit.RiskOfAsync(toolRegistry, toolName, isCli, tenantId, cancellationToken);

    private async ValueTask<string> AgentNameAsync(AgentRun run, Dictionary<Guid, string> cache, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(run.AgentId.Value, out var name)) return name;
        var agent = await agentRegistry.GetAsync(run.AgentId, run.TenantId, cancellationToken: cancellationToken);
        return cache[run.AgentId.Value] = agent?.Name ?? string.Empty;
    }

    private sealed record ApprovalRequestFacts(string? Summary, bool IsCli);

    // The summary holds argument values: as in the pending list, another person's is read only with what the tool asks of a caller.
    // A tool that cannot be told or no longer resolves shows nothing to others.
    private async ValueTask<bool> MaySummarizeAsync(AgentRun run, string? toolName, bool isCli, CancellationToken cancellationToken)
    {
        if (toolRegistry is null || isCli || string.Equals(UserId, run.UserId, StringComparison.OrdinalIgnoreCase)) return true;
        return !string.IsNullOrEmpty(toolName)
            && await toolRegistry.GetDescriptorAsync(toolName, run.TenantId, cancellationToken) is { HideApprovalArguments: false }
            && await ApproverAccess.MayDecideAsync(toolRegistry, User, run.UserId, toolName, run.TenantId, cancellationToken, permissionCatalog);
    }

    /// <summary>The argument summary of a decided call, read from the run's <c>ApprovalRequested</c> event (the tool and the risk come from the audit entry).</summary>
    private async ValueTask<ApprovalRequestFacts?> RequestFactsAsync(AgentRun run, string toolCallId, CancellationToken cancellationToken)
    {
        if (eventStore is null) return null;
        var events = await eventStore.GetByRunAsync(run.TenantId, run.RootRunId ?? run.Id, 0, cancellationToken);
        foreach (var runEvent in events.Where(e => e.Type == AgentRunEventType.ApprovalRequested && e.Data is not null))
        {
            JsonElement data;
            try { data = JsonSerializer.SerializeToElement(runEvent.Data); }
            catch (NotSupportedException) { continue; }
            if (data.ValueKind != JsonValueKind.Object) continue;
            if (!TryGetString(data, "toolCallId", out var id) || !string.Equals(id, toolCallId, StringComparison.Ordinal)) continue;
            string? summary = null;
            var isCli = TryGetString(data, "summary", out var cliSummary);
            if (isCli) summary = cliSummary;
            else if (TryGetString(data, "argumentsSummary", out var storedSummary)) summary = storedSummary;
            else if (TryGetProperty(data, "arguments", out var args)) summary = SummarizeArguments(args.ValueKind == JsonValueKind.String ? args.GetString() : args.GetRawText());
            return new ApprovalRequestFacts(summary, isCli);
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
        bool CanApprove,
        ApprovalRequirement? ApprovalRequirement)
    {
        public string? RequestedByName { get; init; }
        /// <summary>The brand the run was pinned to; null when it was pinned to none.</summary>
        public string? BrandId { get; init; }
        /// <summary>The caller lacks a permission the tool asks of a caller: no arguments and no request text are given.</summary>
        public bool MissingAccess { get; init; }
        /// <summary>The caller holds the permission and still cannot approve, being the one who asked: another person has to.</summary>
        public bool RequiresAnotherPerson { get; init; }
        /// <summary>Nobody else could approve: the caller may, with an authenticator code and a reason.</summary>
        public bool CanSelfApproveWithCode { get; init; }
        /// <summary>The redacted arguments the tool receives (see <see cref="ApprovalArguments"/>); null for a CLI approval, a tool that hides them or an unreadable document.</summary>
        public System.Text.Json.Nodes.JsonObject? Arguments { get; init; }
        public bool ArgumentsTruncated { get; init; }
        public IReadOnlyList<string> ArgumentsTruncatedFields { get; init; } = [];
        /// <summary>The message that originated the call (see <see cref="ApprovalOrigin"/>); null when the run has none.</summary>
        public string? Request { get; init; }
        /// <summary>What the call changes in the stored record, before and after; null when the tool edits nothing that can be read.</summary>
        public IReadOnlyList<ApprovalChange>? Changes { get; init; }
        /// <summary>True when the tool is previewed but this reader could not be shown it, so the call is opened before it is approved.</summary>
        public bool PreviewUnavailable { get; set; }

        /// <summary>What the call would make (see <see cref="IApprovalPreviewSource"/>); null when no source previews the tool.</summary>
        public ApprovalPreview? Preview { get; init; }
    }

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
        string? Reason,
        string? DecidedByName,
        string? DecidedVia,
        string? SentVia)
    {
        /// <summary>The name the run kept for who asked, for an account that is gone or a reader who may not list users.</summary>
        public string? RequestedByName { get; init; }
    }
}
