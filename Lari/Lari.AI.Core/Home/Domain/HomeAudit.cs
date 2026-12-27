namespace Lari.AI.Core.Home.Domain;

/// <summary>How an audited request ended.</summary>
public enum HomeAuditResult
{
    /// <summary>Done.</summary>
    Succeeded,
    /// <summary>Refused by the rules: not granted, wrong tool for the class, a limit or the profile.</summary>
    Refused,
    /// <summary>Waiting for a confirmation or an approval.</summary>
    Pending,
    /// <summary>Tried and failed, including a home that did not answer.</summary>
    Failed
}

/// <summary>One record of who did or read what in the home. It never holds the token.</summary>
/// <param name="Id">The id of the record.</param>
/// <param name="At">When it happened.</param>
/// <param name="Actor">Who asked, and how.</param>
/// <param name="EntityId">The entity.</param>
/// <param name="Action">The action; <see cref="ReadAction"/> for a sensitive read.</param>
/// <param name="Risk">The class applied.</param>
/// <param name="Result">How it ended.</param>
public sealed record HomeAuditEntry(Guid Id, DateTimeOffset At, HomeActor Actor, string EntityId, string Action, HomeRiskClass Risk, HomeAuditResult Result)
{
    /// <summary>The action name of a state read.</summary>
    public const string ReadAction = "read";

    /// <summary>The values of the action.</summary>
    public IReadOnlyDictionary<string, object?> Data { get; init; } = new Dictionary<string, object?>();

    /// <summary>The state before the action.</summary>
    public string? StateBefore { get; init; }

    /// <summary>The state after the action.</summary>
    public string? StateAfter { get; init; }

    /// <summary>Why it was refused or failed.</summary>
    public string? Detail { get; init; }

    /// <summary>How long it took.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>The approval or confirmation that allowed it.</summary>
    public string? ApprovalId { get; init; }
}

/// <summary>What a search of the home audit keeps. Every set criterion applies; newest records come first.</summary>
public sealed record HomeAuditFilter
{
    /// <summary>Only this user.</summary>
    public string? UserId { get; init; }

    /// <summary>Only this entity.</summary>
    public string? EntityId { get; init; }

    /// <summary>Only this channel.</summary>
    public HomeChannel? Channel { get; init; }

    /// <summary>Only records at or after this instant.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only records strictly before this instant.</summary>
    public DateTimeOffset? Before { get; init; }

    /// <summary>The token of <see cref="HomeAuditPage.NextCursor"/>, to continue a search.</summary>
    public string? Cursor { get; init; }

    /// <summary>The most records to return.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>A page of the home audit.</summary>
/// <param name="Items">The records, newest first.</param>
/// <param name="NextCursor">The token for the next page; <c>null</c> on the last one.</param>
public sealed record HomeAuditPage(IReadOnlyList<HomeAuditEntry> Items, string? NextCursor);
