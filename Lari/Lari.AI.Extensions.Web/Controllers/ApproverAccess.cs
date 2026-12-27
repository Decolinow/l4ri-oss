using System.Text.Json;
using System.Security.Claims;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web;

namespace Lari.AI.Api.Controllers;

/// <summary>Why the approval of a paused call is refused.</summary>
internal enum ApprovalRefusal
{
    None,
    NoModuleAccess,
    TargetMissing
}

/// <summary>What a person who reaches another person's call may see and decide.</summary>
internal static class ApproverAccess
{
    /// <summary>The refusal of an approval whose target is gone: approving it would report a change that never happens.</summary>
    internal const string TargetMissingMessage = "What this request names no longer exists. Reject it instead.";
    internal const string TargetMissingCode = "approval_target_missing";
    internal const string NoModuleAccessMessage = "You do not have the permissions this action needs, so you cannot see or approve it.";

    /// <summary>
    /// Whether <paramref name="user"/> may see the arguments of a call and approve it: the requester always, anyone else only with
    /// every permission the tool asks of a caller, or the Administrator role where that role would run the tool in their own chat
    /// (never for a grant-restricted permission, a narrowed token or without a catalogue to tell). Seeing all runs alone does not
    /// give the access of the modules they touch.
    /// </summary>
    internal static async ValueTask<bool> MayDecideAsync(
        IToolRegistry? toolRegistry, ClaimsPrincipal user, string? requestedBy, string toolName, string tenantId, CancellationToken cancellationToken,
        IPermissionCatalog? catalog = null)
    {
        if (toolRegistry is null
            || string.Equals(user.FindFirstValue(ClaimTypes.NameIdentifier), requestedBy, StringComparison.OrdinalIgnoreCase)) return true;
        var descriptor = await toolRegistry.GetDescriptorAsync(toolName, tenantId, cancellationToken);
        if (descriptor is null || descriptor.RequiredPermissions.All(permission => LariAuthorization.Has(user, permission))) return true;
        if (catalog is null || !user.IsInRole(LariRoles.Administrator) || PermissionCeilings.FromPrincipal(user) is not null) return false;
        var snapshot = await catalog.GetAsync(tenantId, cancellationToken);
        return !descriptor.RequiredPermissions.Any(snapshot.IsRestrictedGrant);
    }

    /// <summary>
    /// Whether approving a paused call of <paramref name="accessible"/> is refused, on every screen that approves. A call that is not
    /// found here is not refused: the decision service then answers for it.
    /// </summary>
    internal static async ValueTask<ApprovalRefusal> RefusalAsync(
        IRunStore runStore, IToolRegistry? toolRegistry, IEnumerable<IApprovalPreviewSource>? previewSources, ClaimsPrincipal user,
        AgentRun accessible, string tenantId, string toolCallId, CancellationToken cancellationToken, IPermissionCatalog? catalog = null)
    {
        // Only a delegating run needs the walk: a run holding its own call was already read.
        var targetId = accessible.ToolCallCheckpoint?.WaitingForDelegation is null
            ? accessible.Id
            : await DelegatedApproval.ResolveAsync(runStore, accessible.Id, tenantId, toolCallId, cancellationToken);
        var target = targetId == accessible.Id ? accessible : await runStore.GetAsync(targetId, tenantId, cancellationToken);
        if (target?.ToolCallCheckpoint is not { ApprovalGranted: null, CliApprovalId: null } checkpoint
            || !string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal)
            || checkpoint.Calls.FirstOrDefault(c => c.CallId == toolCallId) is not { } call)
        {
            return ApprovalRefusal.None;
        }

        if (!await MayDecideAsync(toolRegistry, user, target.UserId, call.ToolName, target.TenantId, cancellationToken, catalog))
        {
            return ApprovalRefusal.NoModuleAccess;
        }

        return await IsTargetMissingAsync(previewSources, user, targetId, target, call, cancellationToken)
            ? ApprovalRefusal.TargetMissing
            : ApprovalRefusal.None;
    }

    /// <summary>True when a preview source says what the call names is gone.</summary>
    internal static async ValueTask<bool> IsTargetMissingAsync(
        IEnumerable<IApprovalPreviewSource>? sources, ClaimsPrincipal user, AgentRunId runId, AgentRun run, ToolCallCheckpointEntry call,
        CancellationToken cancellationToken)
        => (await ApprovalPreviews.ReadAsync(sources, new ApprovalPreviewRequest(
            new ToolInvocationContext(call.CallId, call.ToolName, call.ArgumentsJson, runId, run.TenantId)
            {
                UserId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
                BrandId = run.BrandId,
                PermissionCeiling = PermissionCeilings.FromPrincipal(user)
            }, run.UserId), cancellationToken))?.Missing == true;

    /// <summary>
    /// Whether a list, detail or count may show <paramref name="user"/> anything of a call: the host's approval access rules answer as
    /// for an approval, so nothing of a brand or company is shown to who may not approve it. <paramref name="run"/> may be gone: the
    /// rules are still asked, with no pinned scope. A rule that fails hides the call.
    /// </summary>
    internal static async ValueTask<bool> MayShowAsync(
        IEnumerable<IApprovalAccessCheck>? checks, ClaimsPrincipal user, string tenantId, AgentRunId runId, AgentRun? run,
        string toolCallId, string toolName, string? argumentsJson, string? requestedBy, CancellationToken cancellationToken)
        => checks?.Any() != true
            || await ApprovalAccess.MayApproveAsync(checks, new ApprovalPreviewRequest(
                new ToolInvocationContext(toolCallId, toolName, argumentsJson ?? "{}", runId, tenantId)
                {
                    UserId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
                    BrandId = run?.BrandId ?? run?.ToolCallCheckpoint?.BrandId,
                    PermissionCeiling = PermissionCeilings.FromPrincipal(user)
                }, requestedBy), cancellationToken);

    /// <summary><see cref="MayShowAsync"/> for the call a run of the store is on.</summary>
    internal static ValueTask<bool> MayShowCallAsync(
        IEnumerable<IApprovalAccessCheck>? checks, ClaimsPrincipal user, AgentRun run, string toolCallId, CancellationToken cancellationToken)
    {
        var call = run.ToolCallCheckpoint?.Calls.FirstOrDefault(c => string.Equals(c.CallId, toolCallId, StringComparison.Ordinal));
        return MayShowAsync(checks, user, run.TenantId, run.Id, run, toolCallId, call?.ToolName ?? string.Empty, call?.ArgumentsJson,
            run.UserId, cancellationToken);
    }

    /// <summary>
    /// Whether another person's run may be read by <paramref name="user"/>: its transcript holds the same requests and arguments as the
    /// approval of it, and what its delegated runs returned. The reader must reach the scope the run was pinned to and every call it
    /// holds or ever made, delegated ones included. Their own run is always theirs to read.
    /// </summary>
    internal static async ValueTask<bool> MayShowRunAsync(
        IEnumerable<IApprovalAccessCheck>? checks, ClaimsPrincipal user, AgentRun run, IAgentRunEventStore? events,
        CancellationToken cancellationToken)
    {
        var reader = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (checks?.Any() != true || string.Equals(reader, run.UserId, StringComparison.Ordinal)) return true;
        if (!await ApprovalAccess.MayReadWorkAsync(checks, run.TenantId, reader, run.UserId, run.BrandId ?? run.ToolCallCheckpoint?.BrandId,
            PermissionCeilings.FromPrincipal(user), cancellationToken))
        {
            return false;
        }

        foreach (var call in run.ToolCallCheckpoint?.Calls ?? [])
        {
            if (!await MayShowCallAsync(checks, user, run, call.CallId, cancellationToken)) return false;
        }

        // The calls of earlier rounds left the checkpoint; their content is still in the history, under the root of the tree.
        var recorded = events is null
            ? []
            : await events.GetByRunAsync(run.TenantId, run.RootRunId ?? run.Id, 0, cancellationToken);
        if (recorded.Count == 0)
        {
            return await ApprovalAccess.MayReadUnknownWorkAsync(checks, run.TenantId, reader, run.UserId,
                run.BrandId ?? run.ToolCallCheckpoint?.BrandId, PermissionCeilings.FromPrincipal(user), cancellationToken);
        }

        foreach (var (callId, (toolName, arguments)) in RecordedCalls(recorded))
        {
            if (!await MayShowAsync(checks, user, run.TenantId, run.Id, run, callId, toolName, arguments, run.UserId, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    // Every tool call the events name, with the arguments where one of them carries them.
    private static Dictionary<string, (string ToolName, string? Arguments)> RecordedCalls(IReadOnlyList<AgentRunEvent> events)
    {
        var calls = new Dictionary<string, (string ToolName, string? Arguments)>(StringComparer.Ordinal);
        foreach (var runEvent in events)
        {
            if (runEvent.Data is null) continue;
            JsonElement data;
            try { data = JsonSerializer.SerializeToElement(runEvent.Data); }
            catch (NotSupportedException) { continue; }
            if (data.ValueKind != JsonValueKind.Object || Text(data, "toolName") is not { Length: > 0 } toolName) continue;

            var callId = Text(data, "toolCallId") ?? string.Empty;
            var arguments = data.TryGetProperty("arguments", out var found) && found.ValueKind is JsonValueKind.Object or JsonValueKind.String
                ? found.ValueKind == JsonValueKind.String ? found.GetString() : found.GetRawText()
                : null;
            var key = callId.Length == 0 ? toolName : callId;
            if (!calls.TryGetValue(key, out var known) || known.Arguments is null) calls[key] = (toolName, arguments);
        }

        return calls;
    }

    private static string? Text(JsonElement data, string name)
        => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
