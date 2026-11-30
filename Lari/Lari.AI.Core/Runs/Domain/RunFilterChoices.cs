namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// What fills the filter controls of the run history in one cheap call: the agents and the owners seen in a window, with their run counts.
/// Tenant-scoped. <see cref="AgentNamePrefix"/> (narrows the agents) and <see cref="OwnerUserIds"/> (narrows the owners) serve the type-ahead boxes (the rest of a capped list).
/// </summary>
public sealed record RunFilterChoicesQuery(string TenantId)
{
    /// <summary>Default most entries returned per list.</summary>
    public const int DefaultTop = 100;

    /// <summary>Only runs created at or after this instant.</summary>
    public DateTimeOffset? CreatedFrom { get; init; }

    /// <summary>Only runs created strictly before this instant.</summary>
    public DateTimeOffset? CreatedTo { get; init; }

    /// <summary>Only agents whose stored name starts with this text (case-insensitive).</summary>
    public string? AgentNamePrefix { get; init; }

    /// <summary>Only these owners (the caller resolves a typed prefix to user ids); null means every owner.</summary>
    public IReadOnlyCollection<string>? OwnerUserIds { get; init; }

    /// <summary>The most agents and owners returned, by run count; one more is read to know the list was cut.</summary>
    public int Top { get; init; } = DefaultTop;
}

/// <summary>An agent seen in the window: its id, the name stored on its runs (null for runs that predate the snapshot) and how many runs it had.</summary>
public sealed record RunAgentChoice(Guid AgentId, string? AgentName, long Runs);

/// <summary>An owner seen in the window and how many runs they had.</summary>
public sealed record RunOwnerChoice(string UserId, long Runs);

/// <summary>The agents and owners by run count, most first. The flags say a list was cut at <see cref="RunFilterChoicesQuery.Top"/>.</summary>
public sealed record RunFilterChoices(
    IReadOnlyList<RunAgentChoice> Agents,
    IReadOnlyList<RunOwnerChoice> Owners,
    bool AgentsTruncated,
    bool OwnersTruncated);
