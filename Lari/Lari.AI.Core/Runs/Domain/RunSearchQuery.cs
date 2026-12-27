using System.Globalization;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>The order of a run search. Every order ends with the creation time and the run id, so a page boundary is unambiguous.</summary>
public enum RunSearchSort
{
    /// <summary>Newest first (the default).</summary>
    CreatedDesc = 0,

    /// <summary>Oldest first.</summary>
    CreatedAsc = 1,

    /// <summary>Longest first (<see cref="RunLabels.DurationOf"/>); runs that have not ended are last.</summary>
    DurationDesc = 2
}

/// <summary>How much the caller wants to know about the size of the matching set.</summary>
public enum RunCountMode
{
    /// <summary>No count (the default: an exact count is a scan).</summary>
    None = 0,

    /// <summary>A count read up to <see cref="RunSearchQuery.EstimateCap"/> and flagged approximate.</summary>
    Estimate = 1,

    /// <summary>An exact count up to <see cref="RunSearchQuery.ExactCountCap"/>; beyond it the answer is "at least the cap".</summary>
    Exact = 2
}

/// <summary>
/// A tenant-scoped search of the run history. Every filter is optional and the set filters are AND-combined. The default lists every run
/// of the tenant (delegated children included) newest first, fifty at a time.
/// </summary>
public sealed record RunSearchQuery(string TenantId)
{
    /// <summary>Page size used when none is given. 50.</summary>
    public const int DefaultLimit = 50;
    /// <summary>Largest page size. 100.</summary>
    public const int MaxLimit = 100;
    /// <summary>Shortest text a text filter accepts, in characters. 2.</summary>
    public const int MinTextLength = 2;
    /// <summary>Longest text a text filter accepts, in characters. 100.</summary>
    public const int MaxTextLength = 100;
    /// <summary>Cap of an exact count. 10,000.</summary>
    public const int ExactCountCap = 10_000;
    /// <summary>Cap of an estimated count. 100,000.</summary>
    public const int EstimateCap = 100_000;

    /// <summary>Only the runs of this user. The caller sets it for a non-administrator; it is never taken from a request there.</summary>
    public string? OwnerUserId { get; init; }

    /// <summary>Only the runs of this agent (by id: the agent still exists, or the id came from the filter choices).</summary>
    public Guid? AgentId { get; init; }

    /// <summary>Only the runs whose stored agent name (<see cref="AgentRun.AgentName"/>) is exactly this one (ordinal; a deleted agent's runs keep theirs).</summary>
    public string? AgentName { get; init; }

    /// <summary>Only the runs in one of these states; null or empty means every state.</summary>
    public IReadOnlyList<AgentRunState>? States { get; init; }

    /// <summary>Only runs created at or after this instant.</summary>
    public DateTimeOffset? CreatedFrom { get; init; }

    /// <summary>Only runs created strictly before this instant (the interval is half-open).</summary>
    public DateTimeOffset? CreatedTo { get; init; }

    /// <summary>Case-insensitive "contains" over <see cref="AgentRun.InputPreview"/> (the first 200 characters of the message), 2 to 100 characters.</summary>
    public string? Text { get; init; }

    /// <summary>Only the runs of one chat session.</summary>
    public string? SessionId { get; init; }

    /// <summary>Only the runs resolved to this model provider (<see cref="AgentRun.ResolvedChatClientName"/>, ordinal).</summary>
    public string? Provider { get; init; }

    /// <summary>Only the runs resolved to this model (<see cref="AgentRun.ResolvedModelId"/>, ordinal).</summary>
    public string? Model { get; init; }

    /// <summary>Only the runs pinned to this brand (<see cref="AgentRun.BrandId"/>, ordinal).</summary>
    public string? BrandId { get; init; }

    /// <summary>True (the default) lists delegated child runs as well as top-level runs; false lists top-level runs only.</summary>
    public bool IncludeChildren { get; init; } = true;

    /// <summary>The position after the last run of the previous page, as the store returned it in <see cref="RunSearchPage.Next"/>.</summary>
    public RunSearchCursor? Cursor { get; init; }

    /// <summary>Page size, at most <see cref="MaxLimit"/>. Defaults to <see cref="DefaultLimit"/>.</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>The order of the results. Defaults to newest first.</summary>
    public RunSearchSort Sort { get; init; } = RunSearchSort.CreatedDesc;

    /// <summary>How much to count. Defaults to <see cref="RunCountMode.None"/>.</summary>
    public RunCountMode Count { get; init; } = RunCountMode.None;

    /// <summary><see cref="Limit"/> kept inside 1 to <see cref="MaxLimit"/>.</summary>
    public int EffectiveLimit => Math.Clamp(Limit, 1, MaxLimit);

    /// <summary><see cref="Text"/> trimmed, or null when blank. Stores search for this value.</summary>
    public string? TextFilter => string.IsNullOrWhiteSpace(Text) ? null : Text.Trim();

    /// <summary><see cref="AgentName"/> trimmed and cut like the name on a run, or null when blank.</summary>
    public string? AgentNameFilter => RunLabels.ClipAgentName(AgentName);

    /// <summary>The states to match, distinct, or null when every state matches.</summary>
    public IReadOnlyList<AgentRunState>? StateFilter => States is { Count: > 0 } ? States.Distinct().ToArray() : null;

    /// <summary>True when at least one filter narrows the set beyond the tenant (an exact count is allowed only then).</summary>
    public bool HasNarrowingFilter =>
        OwnerUserId is not null || AgentId is not null || AgentNameFilter is not null || StateFilter is not null || CreatedFrom is not null
        || CreatedTo is not null || TextFilter is not null || SessionId is not null || Provider is not null || Model is not null
        || BrandId is not null
        || !IncludeChildren;

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when a value no store can honour is set: a text outside 2 to 100 characters, a limit outside 1 to
    /// <see cref="MaxLimit"/>, an inverted period, or a cursor made for another order. Stores call it first so they agree.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TenantId)) throw new ArgumentException("A tenant is required.", nameof(TenantId));
        if (Limit is < 1 or > MaxLimit) throw new ArgumentOutOfRangeException(nameof(Limit), Limit, $"limit must be between 1 and {MaxLimit}.");
        if (TextFilter is { } text && text.Length is < MinTextLength or > MaxTextLength)
        {
            throw new ArgumentException($"The search text must be {MinTextLength} to {MaxTextLength} characters.", nameof(Text));
        }

        if (CreatedFrom is { } from && CreatedTo is { } to && from >= to)
        {
            throw new ArgumentException("The start of the period must be before its end.", nameof(CreatedFrom));
        }

        if (Cursor is { } cursor && cursor.Sort != Sort)
        {
            throw new ArgumentException("The cursor was made for another sort order.", nameof(Cursor));
        }
    }
}

/// <summary>
/// The keyset position after the last run of a page: its sort key and the tie-breakers (creation time, then run id). The values are those the
/// store read, so a store that keeps coarser time than <see cref="DateTimeOffset"/> compares what it stored. A cursor of one store is not valid
/// for another. The host wraps it in a signed token before a client sees it (see the <c>RunCursorProtector</c> of the web library).
/// </summary>
/// <param name="Sort">The order the position belongs to.</param>
/// <param name="CreatedAtTicks">UTC ticks of the last run's creation time.</param>
/// <param name="Id">The last run's id.</param>
/// <param name="DurationTicks">The last run's duration in ticks (-1 when it had none); only used by <see cref="RunSearchSort.DurationDesc"/>.</param>
public sealed record RunSearchCursor(RunSearchSort Sort, long CreatedAtTicks, Guid Id, long DurationTicks = 0)
{
    /// <summary>The position after <paramref name="run"/> in the order <paramref name="sort"/>.</summary>
    public static RunSearchCursor After(AgentRun run, RunSearchSort sort)
        => new(sort, run.CreatedAt.UtcTicks, run.Id.Value, sort == RunSearchSort.DurationDesc ? DurationKey(run) : 0);

    /// <summary>The duration of a run as the sort key: ticks, or -1 when the run has not ended (so it sorts last).</summary>
    public static long DurationKey(AgentRun run) => RunLabels.DurationOf(run) is { } duration ? Math.Max(0, duration.Ticks) : -1;

    /// <summary>The cursor as text for a signed token; <see cref="TryParse"/> reads it back.</summary>
    public string Serialize()
        => string.Create(CultureInfo.InvariantCulture, $"{(int)Sort}|{CreatedAtTicks}|{Id:N}|{DurationTicks}");

    /// <summary>Reads <see cref="Serialize"/>'s text; false for anything else.</summary>
    public static bool TryParse(string? text, out RunSearchCursor cursor)
    {
        cursor = default!;
        if (string.IsNullOrEmpty(text) || text.Length > 100) return false;
        var parts = text.Split('|');
        if (parts.Length != 4
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var sort) || !Enum.IsDefined((RunSearchSort)sort)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var created)
            || created > DateTime.MaxValue.Ticks
            || !Guid.TryParseExact(parts[2], "N", out var id)
            || !long.TryParse(parts[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var duration))
        {
            return false;
        }

        cursor = new RunSearchCursor((RunSearchSort)sort, created, id, duration);
        return true;
    }
}

/// <summary>The size of the matching set as asked by <see cref="RunSearchQuery.Count"/>.</summary>
/// <param name="Value">The count; at most the cap of the mode.</param>
/// <param name="Capped">True when the count stopped at the cap (the set is at least that large).</param>
/// <param name="Approximate">True for <see cref="RunCountMode.Estimate"/>.</param>
public sealed record RunCount(long Value, bool Capped, bool Approximate);

/// <summary>One page of a run search. <see cref="Next"/> is null on the last page.</summary>
public sealed record RunSearchPage(IReadOnlyList<AgentRun> Items, RunSearchCursor? Next, RunCount? Count = null)
{
    /// <summary>True when another page follows.</summary>
    public bool HasMore => Next is not null;
}

/// <summary>The rules every store applies to a search, in one place so the three stores and the tests agree.</summary>
public static class RunSearchRules
{
    /// <summary>True when <paramref name="run"/> satisfies every filter of <paramref name="query"/> (the cursor and the limit aside). The in-memory store and the contract oracle use it.</summary>
    public static bool Matches(AgentRun run, RunSearchQuery query)
    {
        if (!run.TenantId.Equals(query.TenantId, StringComparison.Ordinal)) return false;
        if (query.OwnerUserId is { } owner && !run.UserId.Equals(owner, StringComparison.Ordinal)) return false;
        if (query.AgentId is { } agent && run.AgentId.Value != agent) return false;
        if (query.AgentNameFilter is { } name && !string.Equals(run.AgentName, name, StringComparison.Ordinal)) return false;
        if (query.StateFilter is { } states && !states.Contains(run.State)) return false;
        if (query.CreatedFrom is { } from && run.CreatedAt < from) return false;
        if (query.CreatedTo is { } to && run.CreatedAt >= to) return false;
        if (query.TextFilter is { } text && (run.InputPreview is null || !run.InputPreview.Contains(text, StringComparison.OrdinalIgnoreCase))) return false;
        if (query.SessionId is { } session && !string.Equals(run.SessionId, session, StringComparison.Ordinal)) return false;
        if (query.Provider is { } provider && !string.Equals(run.ResolvedChatClientName, provider, StringComparison.Ordinal)) return false;
        if (query.Model is { } model && !string.Equals(run.ResolvedModelId, model, StringComparison.Ordinal)) return false;
        if (query.BrandId is { } brand && !string.Equals(run.BrandId, brand, StringComparison.Ordinal)) return false;
        if (!query.IncludeChildren && run.ParentRunId is not null) return false;
        return true;
    }

    /// <summary>True when <paramref name="run"/> comes strictly after <paramref name="cursor"/> in the order of <see cref="RunSearchCursor.Sort"/>.</summary>
    public static bool IsAfter(AgentRun run, RunSearchCursor cursor)
    {
        var created = run.CreatedAt.UtcTicks;
        var id = run.Id.Value;
        switch (cursor.Sort)
        {
            case RunSearchSort.CreatedAsc:
                return created > cursor.CreatedAtTicks || (created == cursor.CreatedAtTicks && id.CompareTo(cursor.Id) > 0);
            case RunSearchSort.DurationDesc:
                var duration = RunSearchCursor.DurationKey(run);
                return duration < cursor.DurationTicks
                    || (duration == cursor.DurationTicks
                        && (created < cursor.CreatedAtTicks || (created == cursor.CreatedAtTicks && id.CompareTo(cursor.Id) < 0)));
            default:
                return created < cursor.CreatedAtTicks || (created == cursor.CreatedAtTicks && id.CompareTo(cursor.Id) < 0);
        }
    }

    /// <summary>Sorts runs in the order of <paramref name="sort"/> (the total order the cursor follows).</summary>
    public static IOrderedEnumerable<AgentRun> Order(IEnumerable<AgentRun> runs, RunSearchSort sort) => sort switch
    {
        RunSearchSort.CreatedAsc => runs.OrderBy(run => run.CreatedAt.UtcTicks).ThenBy(run => run.Id.Value),
        RunSearchSort.DurationDesc => runs.OrderByDescending(RunSearchCursor.DurationKey)
            .ThenByDescending(run => run.CreatedAt.UtcTicks).ThenByDescending(run => run.Id.Value),
        _ => runs.OrderByDescending(run => run.CreatedAt.UtcTicks).ThenByDescending(run => run.Id.Value)
    };
}
