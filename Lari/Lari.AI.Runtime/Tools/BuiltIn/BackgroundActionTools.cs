using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.BackgroundActions;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// The agent-facing view of background actions: <c>get_background_action</c> and <c>list_background_actions</c>. They are the only way a
/// model learns what became of an action, because a background result is never added to the run. Both are read-only and need no
/// approval, and they see only actions of the same tenant, user and agent as the run asking: an id from anywhere else answers
/// exactly like an id that does not exist.
/// </summary>
/// <remarks>
/// <see cref="Lari.AI.Runtime.Agents.Application.InMemoryAgentRuntime"/> offers these tools to an agent that has at least one tool in
/// <see cref="ToolExecutionMode.Background"/>; they are registered with the other built-in tools.
/// </remarks>
public sealed class BackgroundActionTools(IBackgroundActionService actions, IRunStore runStore)
{
    /// <summary>Name of the tool that returns one background action.</summary>
    public const string GetToolName = "get_background_action";
    /// <summary>Name of the tool that lists background actions.</summary>
    public const string ListToolName = "list_background_actions";

    private const int DefaultListLimit = 10;
    private const int MaxListLimit = 50;
    private const int MaxResultCharactersForModel = 32_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private static readonly string NotFound = JsonSerializer.Serialize(
        new { error = "not_found", message = "No background action with that id is available to this agent." }, Json);

    /// <summary>
    /// The <c>get_background_action</c> tool: returns the status and result of one background action the agent requested.
    /// </summary>
    [LariTool(
        GetToolName, Annotation = "Checking background action ${actionId}",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Returns the status of a background action this agent requested earlier: its tool, status (PendingApproval, Approved, Running, Succeeded, Failed, Rejected, Expired or Cancelled), when it was requested, decided and finished, the reason of a decision, and its result or error. The result of a background action is not added to the conversation by itself; call this to read it.")]
    public async Task<string> GetBackgroundAction(
        ToolInvocationContext context,
        [Description("The actionId returned when the background tool was called.")] string actionId,
        CancellationToken cancellationToken = default)
    {
        var scope = await ScopeAsync(context, cancellationToken).ConfigureAwait(false);
        if (scope is null || string.IsNullOrWhiteSpace(actionId))
        {
            return NotFound;
        }

        var action = await actions.GetAsync(context.TenantId, actionId.Trim(), cancellationToken).ConfigureAwait(false);
        // Another tenant's id reads as absent from the store; another user's or agent's id is refused here with the same answer.
        if (action is null || !InScope(action, scope.Value))
        {
            return NotFound;
        }

        return JsonSerializer.Serialize(Detail(action), Json);
    }

    /// <summary>
    /// The <c>list_background_actions</c> tool: lists the background actions the agent requested for the user, newest first.
    /// </summary>
    [LariTool(
        ListToolName, Annotation = "Listing background actions",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Lists the background actions this agent requested for this user, newest first, without their results (use get_background_action for one). Optional filters: status, toolName, since (ISO 8601 time), currentSessionOnly. Pass the returned nextCursor as cursor to read the next page.")]
    public async Task<string> ListBackgroundActions(
        ToolInvocationContext context,
        [Description("Only actions in this status: PendingApproval, Approved, Running, Succeeded, Failed, Rejected, Expired or Cancelled.")] string? status = null,
        [Description("Only actions of this tool.")] string? toolName = null,
        [Description("Only actions requested at or after this ISO 8601 time, for example 2026-01-31T09:00:00Z.")] string? since = null,
        [Description("How many actions to return, from 1 to 50. Default 10.")] int limit = DefaultListLimit,
        [Description("The nextCursor of a previous page.")] string? cursor = null,
        [Description("When true, only actions requested in the current conversation.")] bool currentSessionOnly = false,
        CancellationToken cancellationToken = default)
    {
        var scope = await ScopeAsync(context, cancellationToken).ConfigureAwait(false);
        if (scope is null)
        {
            return JsonSerializer.Serialize(new { items = Array.Empty<object>(), nextCursor = (string?)null }, Json);
        }

        IReadOnlyList<BackgroundActionStatus>? statuses = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<BackgroundActionStatus>(status.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return JsonSerializer.Serialize(new { error = "invalid_status", message = "status must be one of: " + string.Join(", ", Enum.GetNames<BackgroundActionStatus>()) }, Json);
            }

            statuses = [parsed];
        }

        DateTimeOffset? sinceTime = null;
        if (!string.IsNullOrWhiteSpace(since))
        {
            if (!DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedSince))
            {
                return JsonSerializer.Serialize(new { error = "invalid_since", message = "since must be an ISO 8601 time." }, Json);
            }

            sinceTime = parsedSince;
        }

        if (!string.IsNullOrWhiteSpace(cursor) && !BackgroundActionCursor.TryDecode(cursor, out _, out _))
        {
            return JsonSerializer.Serialize(new { error = "invalid_cursor", message = "cursor is not valid; pass the nextCursor of the previous page." }, Json);
        }

        var pageSize = Math.Clamp(limit <= 0 ? DefaultListLimit : limit, 1, MaxListLimit);
        var query = new BackgroundActionQuery(context.TenantId)
        {
            UserId = scope.Value.UserId,
            AgentId = scope.Value.AgentId,
            SessionId = currentSessionOnly && !string.IsNullOrWhiteSpace(context.SessionId) ? context.SessionId : null,
            ToolName = string.IsNullOrWhiteSpace(toolName) ? null : toolName.Trim(),
            Statuses = statuses,
            Since = sinceTime,
            Cursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor,
            // One more than asked tells whether a next page exists.
            Limit = pageSize + 1
        };
        var page = await actions.ListAsync(query, cancellationToken).ConfigureAwait(false);
        var items = page.Take(pageSize).ToList();
        var next = page.Count > pageSize && items.Count > 0 ? BackgroundActionCursor.Encode(items[^1]) : null;
        return JsonSerializer.Serialize(new { items = items.Select(Summary).ToList(), nextCursor = next }, Json);
    }

    private readonly record struct Scope(string UserId, Guid AgentId);

    // The run is the source of truth for who is asking and which agent runs; the tool call carries neither the agent nor a trusted user.
    private async Task<Scope?> ScopeAsync(ToolInvocationContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.UserId))
        {
            return null;
        }

        var run = await runStore.GetAsync(context.RunId, context.TenantId, cancellationToken).ConfigureAwait(false);
        return run is null || !string.Equals(run.TenantId, context.TenantId, StringComparison.Ordinal)
            ? null
            : new Scope(context.UserId, run.AgentId.Value);
    }

    private static bool InScope(BackgroundAction action, Scope scope)
        => string.Equals(action.UserId, scope.UserId, StringComparison.Ordinal) && action.AgentId == scope.AgentId;

    private static string? DecidedBySummary(BackgroundAction action)
        => action.DecidedBy is null ? null : string.Equals(action.DecidedBy, "system", StringComparison.Ordinal) ? "system" : "user";

    private static object Summary(BackgroundAction action) => new
    {
        actionId = action.Id,
        toolName = action.ToolName,
        status = action.Status.ToString(),
        requestedAt = action.RequestedAt,
        decidedAt = action.DecidedAt,
        finishedAt = action.FinishedAt,
        argumentsSummary = action.ArgumentsSummary
    };

    private static object Detail(BackgroundAction action)
    {
        (string Text, bool Truncated)? result = action.Result is null ? null : SensitiveText.RedactAndCap(action.Result, MaxResultCharactersForModel);
        return new
        {
            actionId = action.Id,
            toolName = action.ToolName,
            status = action.Status.ToString(),
            requestedAt = action.RequestedAt,
            decidedAt = action.DecidedAt,
            finishedAt = action.FinishedAt,
            decidedBy = DecidedBySummary(action),
            reason = action.DecisionReason,
            argumentsSummary = action.ArgumentsSummary,
            result = result?.Text,
            resultTruncated = result is { } r && (r.Truncated || action.ResultTruncated) ? true : (bool?)null,
            resultReference = action.ResultReference,
            error = action.Error,
            errorCode = action.ErrorCode,
            progressPercent = action.ProgressPercent,
            progressMessage = action.ProgressMessage
        };
    }
}
