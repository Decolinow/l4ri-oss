using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Extensions.Web.RunHistory;

/// <summary>The filters of the run history, as they arrive in the query string of <c>GET /api/lari/runs</c> and <c>GET /api/admin/runs</c>.</summary>
public sealed class RunHistoryFilters
{
    /// <summary>One agent, by id.</summary>
    [FromQuery(Name = "agentId")] public Guid? AgentId { get; init; }

    /// <summary>One agent, by the name stored on its runs (exact), for a deleted agent and for the name box.</summary>
    [FromQuery(Name = "agentName")] public string? AgentName { get; init; }

    /// <summary>One or more run states, repeated (<c>state=Failed&amp;state=TimedOut</c>) or separated by commas.</summary>
    [FromQuery(Name = "state")] public string[]? State { get; init; }

    /// <summary>Runs created at or after this time (UTC).</summary>
    [FromQuery(Name = "from")] public DateTimeOffset? From { get; init; }

    /// <summary>Runs created before this time (UTC).</summary>
    [FromQuery(Name = "to")] public DateTimeOffset? To { get; init; }

    /// <summary>Text contained in the first 200 characters of the user message, 2 to 100 characters.</summary>
    [FromQuery(Name = "q")] public string? Q { get; init; }

    /// <summary>Runs of one session (exact id, trimmed).</summary>
    [FromQuery(Name = "sessionId")] public string? SessionId { get; init; }
    /// <summary>Runs that used this provider (trimmed; empty means no filter).</summary>
    [FromQuery(Name = "provider")] public string? Provider { get; init; }
    /// <summary>Runs that used this model (trimmed; empty means no filter).</summary>
    [FromQuery(Name = "model")] public string? Model { get; init; }

    /// <summary>Runs the host pinned to this brand (exact id, trimmed; empty means no filter).</summary>
    [FromQuery(Name = "brandId")] public string? BrandId { get; init; }

    /// <summary>False hides delegated child runs (the default lists them, each with its parent).</summary>
    [FromQuery(Name = "includeChildren")] public bool IncludeChildren { get; init; } = true;

    /// <summary>The <c>nextCursor</c> of the previous page.</summary>
    [FromQuery(Name = "cursor")] public string? Cursor { get; init; }

    /// <summary>Page size, 1 to <see cref="RunSearchQuery.MaxLimit"/> (100); default <see cref="RunSearchQuery.DefaultLimit"/> (50). Another value is refused with <c>invalid_limit</c>.</summary>
    [FromQuery(Name = "limit")] public int Limit { get; init; } = RunSearchQuery.DefaultLimit;

    /// <summary><c>created_desc</c> (default), <c>created_asc</c> or <c>duration_desc</c>.</summary>
    [FromQuery(Name = "sort")] public string? Sort { get; init; }

    /// <summary><c>none</c> (default), <c>estimate</c> or <c>exact</c>.</summary>
    [FromQuery(Name = "count")] public string? Count { get; init; }

    /// <summary>The owner (the administrator route only).</summary>
    [FromQuery(Name = "userId")] public string? UserId { get; init; }
}

/// <summary>A refused request: a stable machine code and a message. It carries no status code: <see cref="ToResult"/> always answers <c>400</c>.</summary>
public sealed record RunHistoryError(string Code, string Message)
{
    /// <summary>The refusal as a <c>400</c> response with the body <c>{ code, message }</c>.</summary>
    public IActionResult ToResult() => new BadRequestObjectResult(new { code = Code, message = Message });
}

/// <summary>
/// Builds a <see cref="RunSearchQuery"/> from the filters of a request and turns a page of runs into the rows of the history: the agent label
/// (<see cref="AgentLabelResolver"/>, the rule of the usage analytics), the owner, the delegated-run count, the cost and the approval flag.
/// The enrichment is one grouped query per kind for the whole page (children, ledger cost, agents of the page, owners of the page), never one per row.
/// </summary>
public sealed class RunHistoryService(
    IRunStore runStore,
    IAgentRegistry agentRegistry,
    RunCursorProtector cursors,
    IUserAccessStore? users = null,
    IEmbeddingUsageStore? ledger = null,
    TimeProvider? timeProvider = null)
{
    /// <summary>The state names a client may filter on, in lifecycle order.</summary>
    public static IReadOnlyList<string> StateNames { get; } = Enum.GetNames<AgentRunState>();

    /// <summary>Validates the filters and builds the query. <paramref name="ownerUserId"/> is the forced owner (a non-administrator, or the own route), or null for every owner.</summary>
    public (RunSearchQuery? Query, RunHistoryError? Error) BuildQuery(RunHistoryFilters filters, string tenantId, string? ownerUserId, bool mayChooseOwner)
    {
        if (filters.Limit is < 1 or > RunSearchQuery.MaxLimit)
        {
            return (null, new("invalid_limit", $"limit must be between 1 and {RunSearchQuery.MaxLimit}."));
        }

        if (!mayChooseOwner && !string.IsNullOrWhiteSpace(filters.UserId))
        {
            return (null, new("user_filter_not_allowed", "The user filter is only available on the administrator route."));
        }

        var sort = RunSearchSort.CreatedDesc;
        if (!string.IsNullOrWhiteSpace(filters.Sort))
        {
            switch (filters.Sort.Trim().ToLowerInvariant())
            {
                case "created_desc": break;
                case "created_asc": sort = RunSearchSort.CreatedAsc; break;
                case "duration_desc": sort = RunSearchSort.DurationDesc; break;
                default: return (null, new("invalid_sort", "sort must be created_desc, created_asc or duration_desc."));
            }
        }

        var count = RunCountMode.None;
        if (!string.IsNullOrWhiteSpace(filters.Count))
        {
            switch (filters.Count.Trim().ToLowerInvariant())
            {
                case "none": break;
                case "estimate": count = RunCountMode.Estimate; break;
                case "exact": count = RunCountMode.Exact; break;
                default: return (null, new("invalid_count", "count must be none, estimate or exact."));
            }
        }

        List<AgentRunState>? states = null;
        foreach (var value in (filters.State ?? []).SelectMany(item => (item ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!Enum.TryParse<AgentRunState>(value, ignoreCase: true, out var state) || !Enum.IsDefined(state))
            {
                return (null, new("invalid_state", $"Unknown run state '{value}'."));
            }

            (states ??= []).Add(state);
        }

        var text = string.IsNullOrWhiteSpace(filters.Q) ? null : filters.Q.Trim();
        if (text is not null && text.Length is < RunSearchQuery.MinTextLength or > RunSearchQuery.MaxTextLength)
        {
            return (null, new("invalid_text", $"The search text must be {RunSearchQuery.MinTextLength} to {RunSearchQuery.MaxTextLength} characters."));
        }

        if (filters.From is { } from && filters.To is { } to && from >= to)
        {
            return (null, new("invalid_period", "The start of the period must be before its end."));
        }

        RunSearchCursor? position = null;
        if (!string.IsNullOrWhiteSpace(filters.Cursor) && !cursors.TryUnprotect(tenantId, filters.Cursor.Trim(), sort, out position))
        {
            return (null, new("invalid_cursor", "The cursor is not valid for this request. Reload the list."));
        }

        var owner = ownerUserId ?? (mayChooseOwner && !string.IsNullOrWhiteSpace(filters.UserId) ? filters.UserId.Trim() : null);
        var query = new RunSearchQuery(tenantId)
        {
            OwnerUserId = owner,
            AgentId = filters.AgentId,
            AgentName = filters.AgentName,
            States = states,
            CreatedFrom = filters.From,
            CreatedTo = filters.To,
            Text = text,
            SessionId = string.IsNullOrWhiteSpace(filters.SessionId) ? null : filters.SessionId.Trim(),
            Provider = string.IsNullOrWhiteSpace(filters.Provider) ? null : filters.Provider.Trim(),
            Model = string.IsNullOrWhiteSpace(filters.Model) ? null : filters.Model.Trim(),
            BrandId = string.IsNullOrWhiteSpace(filters.BrandId) ? null : filters.BrandId.Trim(),
            IncludeChildren = filters.IncludeChildren,
            Cursor = position,
            Limit = filters.Limit,
            Sort = sort,
            Count = count
        };

        if (count == RunCountMode.Exact && !query.HasNarrowingFilter)
        {
            return (null, new("count_requires_filter", "An exact count needs at least one filter; use count=estimate for the whole history."));
        }

        return (query, null);
    }

    /// <summary>The names of the filters a request set, for the audit entry (never their values).</summary>
    public static string[] SetFilterNames(RunHistoryFilters filters)
    {
        var names = new List<string>();
        if (filters.AgentId is not null) names.Add("agentId");
        if (!string.IsNullOrWhiteSpace(filters.AgentName)) names.Add("agentName");
        if (filters.State is { Length: > 0 }) names.Add("state");
        if (filters.From is not null) names.Add("from");
        if (filters.To is not null) names.Add("to");
        if (!string.IsNullOrWhiteSpace(filters.Q)) names.Add("q");
        if (!string.IsNullOrWhiteSpace(filters.SessionId)) names.Add("sessionId");
        if (!string.IsNullOrWhiteSpace(filters.Provider)) names.Add("provider");
        if (!string.IsNullOrWhiteSpace(filters.Model)) names.Add("model");
        if (!string.IsNullOrWhiteSpace(filters.BrandId)) names.Add("brandId");
        if (!filters.IncludeChildren) names.Add("includeChildren");
        if (!string.IsNullOrWhiteSpace(filters.UserId)) names.Add("userId");
        if (!string.IsNullOrWhiteSpace(filters.Sort)) names.Add("sort");
        return [.. names];
    }

    // A worker reports every half lease (2.5 minutes) at most and an interrupted run is only ended after 5: a report this late says the
    // worker is probably gone while the run still shows as running. A run with no report yet is measured from its creation, since
    // a worker that died before the first one left nothing else.
    private static readonly TimeSpan HeartbeatOverdueAfter = TimeSpan.FromMinutes(3);

    private static bool IsHeartbeatOverdue(AgentRun run, DateTimeOffset now)
        => run.State == AgentRunState.Running && now - (run.LastHeartbeatAt ?? run.CreatedAt) > HeartbeatOverdueAfter;

    /// <summary>Most pages of the store read for one page of a restricted reader, so a single request stays bounded.</summary>
    private const int MaxSkippedPages = 50;

    /// <summary>Runs the search and enriches the page.</summary>
    public async Task<(object Body, int Returned)> ListAsync(
        RunSearchQuery query, CancellationToken cancellationToken, Func<AgentRun, ValueTask<bool>>? mayShow = null)
    {
        var page = await runStore.SearchAsync(query, cancellationToken);
        var runs = page.Items;
        if (mayShow is not null)
        {
            // A page may come back short; the cursor still continues after the last run of the store's page. A page with
            // nothing to show is skipped, so the reader is not handed empty pages that promise more.
            var shown = new List<AgentRun>(runs.Count);
            for (var read = 1; ; read++)
            {
                foreach (var run in page.Items)
                {
                    if (await mayShow(run)) shown.Add(run);
                }

                if (shown.Count > 0 || page.Next is null || read >= MaxSkippedPages) break;
                page = await runStore.SearchAsync(query with { Cursor = page.Next }, cancellationToken);
            }

            runs = shown;
        }

        var agentLabels = await AgentLabelResolver.ResolveAsync(
            agentRegistry,
            query.TenantId,
            runs.GroupBy(run => run.AgentId.Value.ToString("D")).Select(group =>
                new KeyValuePair<string, string?>(group.Key, group.Select(run => run.AgentName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)))),
            cancellationToken);
        var owners = await OwnersAsync(query.TenantId, runs.Select(run => run.UserId), cancellationToken);
        var children = runs.Count == 0
            ? new Dictionary<Guid, int>()
            : await runStore.CountChildRunsAsync(query.TenantId, runs.Select(run => run.Id).ToArray(), cancellationToken);
        var costs = await CostsAsync(query.TenantId, runs, cancellationToken);

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var items = runs.Select(run =>
        {
            var agentKey = run.AgentId.Value.ToString("D");
            var (agentName, agentDeleted) = agentLabels.TryGetValue(agentKey, out var label) ? label : (run.AgentName, true);
            owners.TryGetValue(run.UserId, out var owner);
            // A deleted account is still named by the copy the run kept.
            owner.Name ??= run.UserName;
            costs.TryGetValue(run.Id.Value.ToString("D"), out var cost);
            return new
            {
                runId = run.Id.Value,
                sessionId = run.SessionId,
                agent = new { id = run.AgentId.Value, name = agentName, deleted = agentDeleted, shortId = AgentLabelResolver.ShortId(agentKey) },
                // The old flat field, kept so a client that has not moved to `agent` yet shows a name (never a guid).
                agentName = agentName ?? "Unknown agent",
                owner = new { id = run.UserId, name = owner.Name, deleted = owner.Deleted },
                summary = Summarize(run),
                state = run.State.ToString(),
                failureReason = FailureReasonOf(run),
                heartbeatOverdue = IsHeartbeatOverdue(run, now),
                createdAt = run.CreatedAt,
                startedAt = run.StartedAt,
                completedAt = run.CompletedAt,
                durationMs = RunLabels.DurationOf(run) is { } duration ? (long?)Math.Max(0, (long)duration.TotalMilliseconds) : null,
                executionMode = run.ExecutionMode.ToString(),
                provider = run.ResolvedChatClientName,
                model = run.ResolvedModelId,
                brandId = run.BrandId,
                parentRunId = run.ParentRunId?.Value,
                rootRunId = run.RootRunId?.Value,
                isDelegated = run.ParentRunId is not null,
                childCount = children.GetValueOrDefault(run.Id.Value),
                cost,
                hasApproval = run.HadApproval || run.State == AgentRunState.WaitingForApproval
            };
        }).ToArray();

        var body = new
        {
            items,
            limit = query.EffectiveLimit,
            hasMore = page.HasMore,
            nextCursor = page.Next is { } next ? cursors.Protect(query.TenantId, next) : null,
            // The store's count includes runs the reader is not shown, so it is left out when a filter applies.
            count = mayShow is null && page.Count is { } counted ? new { value = counted.Value, capped = counted.Capped, approximate = counted.Approximate } : null
        };
        return (body, items.Length);
    }

    /// <summary>The owner label of each user id of a page: the display name from the user store, flagged deleted when the account is gone.</summary>
    private async Task<Dictionary<string, (string? Name, bool Deleted)>> OwnersAsync(
        string tenantId, IEnumerable<string> userIds, CancellationToken cancellationToken)
    {
        var owners = new Dictionary<string, (string? Name, bool Deleted)>(StringComparer.Ordinal);
        foreach (var id in userIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal))
        {
            if (users is null)
            {
                owners[id] = (null, false);
                continue;
            }

            try
            {
                var account = await users.GetByIdAsync(tenantId, id, cancellationToken);
                owners[id] = account is null
                    ? (null, true)
                    : (string.IsNullOrWhiteSpace(account.Profile.DisplayName) ? account.Profile.Email : account.Profile.DisplayName, false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A user store that cannot answer must not hide the runs.
                owners[id] = (null, false);
            }
        }

        return owners;
    }

    /// <summary>
    /// The cost of each run of the page from the usage ledger, in one grouped query over the time window the runs span. A ledger that does
    /// not know the cost, or fails, leaves the column empty (null) rather than failing the list.
    /// </summary>
    private async Task<Dictionary<string, object>> CostsAsync(string tenantId, IReadOnlyList<AgentRun> runs, CancellationToken cancellationToken)
    {
        var costs = new Dictionary<string, object>(StringComparer.Ordinal);
        if (ledger is null || runs.Count == 0) return costs;

        var now = DateTimeOffset.UtcNow;
        var since = runs.Min(run => run.CreatedAt).AddMinutes(-1);
        var until = runs.Max(run => run.CompletedAt ?? now).AddMinutes(5);
        try
        {
            var sums = await ledger.SumCostByRunAsync(tenantId, runs.Select(run => run.Id.Value.ToString("D")).ToArray(), since, until, cancellationToken);
            foreach (var group in sums.GroupBy(sum => sum.RunId, StringComparer.Ordinal))
            {
                // Rows of one run in several currencies are rare; the page shows the currency that holds most of the cost.
                var main = group.OrderByDescending(sum => sum.Cost).First();
                costs[group.Key] = new { amount = main.Cost, currency = main.Currency, estimated = group.Any(sum => sum.Estimated) };
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            costs.Clear();
        }

        return costs;
    }

    /// <summary>The short text of the list row: the start of the user message (a long message saved as a file shows its preview), cut to 80 characters.</summary>
    /// <summary>Why a failed, timed out or capped run ended, on one line; null otherwise.</summary>
    internal static string? FailureReasonOf(AgentRun run)
    {
        if (run.State is not (AgentRunState.Failed or AgentRunState.TimedOut or AgentRunState.Capped) || string.IsNullOrWhiteSpace(run.ErrorMessage)) return null;
        var line = run.ErrorMessage.Trim().Split('\n', 2)[0].Trim();
        const int maximumLength = 600;
        return line.Length <= maximumLength ? line : $"{line[..(maximumLength - 1)].TrimEnd()}…";
    }

    internal static string Summarize(AgentRun run)
    {
        var plain = run.InputPreview ?? LargeInputNotice.PlainText(run.Input);
        var normalized = string.Join(' ', (plain.Length > 600 ? plain[..600] : plain).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        const int maximumLength = 80;
        return normalized.Length <= maximumLength ? normalized : $"{normalized[..(maximumLength - 1)].TrimEnd()}…";
    }

    /// <summary>
    /// The choices that fill the filter controls: the agents (current name or stored name, deleted flag, run count) and the users seen in the
    /// window, capped, with a <c>truncated</c> flag. <paramref name="prefix"/> narrows both lists by name for the type-ahead boxes.
    /// </summary>
    public async Task<object> FilterChoicesAsync(
        string tenantId, DateTimeOffset from, DateTimeOffset? to, string? prefix, CancellationToken cancellationToken)
    {
        var text = string.IsNullOrWhiteSpace(prefix) ? null : prefix.Trim();
        IReadOnlyCollection<string>? ownerIds = null;
        if (text is not null && users is not null)
        {
            var profiles = await users.ListProfilesAsync(tenantId, cancellationToken);
            ownerIds = profiles
                .Where(profile => profile.DisplayName.StartsWith(text, StringComparison.OrdinalIgnoreCase)
                    || profile.Email.StartsWith(text, StringComparison.OrdinalIgnoreCase)
                    || profile.UserName.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                .Select(profile => profile.UserId).ToArray();
        }

        var choices = await runStore.GetFilterChoicesAsync(
            new RunFilterChoicesQuery(tenantId) { CreatedFrom = from, CreatedTo = to, AgentNamePrefix = text, OwnerUserIds = ownerIds },
            cancellationToken);

        var labels = await AgentLabelResolver.ResolveAsync(
            agentRegistry,
            tenantId,
            choices.Agents.Select(agent => new KeyValuePair<string, string?>(agent.AgentId.ToString("D"), agent.AgentName)),
            cancellationToken);
        var owners = await OwnersAsync(tenantId, choices.Owners.Select(owner => owner.UserId), cancellationToken);

        return new
        {
            agents = choices.Agents.Select(agent =>
            {
                var key = agent.AgentId.ToString("D");
                var (name, deleted) = labels.TryGetValue(key, out var label) ? label : (agent.AgentName, true);
                return new { id = agent.AgentId, name, deleted, shortId = AgentLabelResolver.ShortId(key), runs = agent.Runs };
            }).ToArray(),
            users = choices.Owners.Select(owner =>
            {
                owners.TryGetValue(owner.UserId, out var label);
                return new { id = owner.UserId, name = label.Name, deleted = label.Deleted, runs = owner.Runs };
            }).ToArray(),
            states = StateNames,
            truncated = choices.AgentsTruncated || choices.OwnersTruncated,
            agentsTruncated = choices.AgentsTruncated,
            usersTruncated = choices.OwnersTruncated,
            from,
            to
        };
    }
}
