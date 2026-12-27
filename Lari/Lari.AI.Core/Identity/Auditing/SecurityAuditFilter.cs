namespace Lari.AI.Core.Identity.Auditing;

/// <summary>
/// What a search of the security audit trail keeps. Every set criterion applies (they are combined with "and"); an empty filter
/// keeps every entry of the tenant.
/// </summary>
public sealed record SecurityAuditFilter
{
    /// <summary>Only entries of this user; blank means all users.</summary>
    public string? UserId { get; init; }

    /// <summary>Only entries that came from exactly this address; blank means any.</summary>
    public string? SourceIp { get; init; }

    /// <summary>Only entries recorded at or after this instant.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only entries recorded strictly before this instant.</summary>
    public DateTimeOffset? Before { get; init; }

    /// <summary>Only this kind of event.</summary>
    public SecurityAuditAction? Action { get; init; }

    /// <summary>Leaves out successful sign-ins (<see cref="SignInActions"/>). Ignored when <see cref="Action"/> is set.</summary>
    public bool ExcludeSignIns { get; init; }

    /// <summary>The actions <see cref="ExcludeSignIns"/> leaves out. A failed sign-in or code is not one of them.</summary>
    public static IReadOnlyList<SecurityAuditAction> SignInActions { get; } =
        [SecurityAuditAction.LoginSucceeded, SecurityAuditAction.MfaChallengeSucceeded];

    /// <summary>Leaves out the events that only record that somebody looked (<see cref="ViewActions"/>). Ignored when <see cref="Action"/> is set.</summary>
    public bool ExcludeViews { get; init; }

    /// <summary>The actions <see cref="ExcludeViews"/> leaves out. Reading another user's memories is not one of them.</summary>
    public static IReadOnlyList<SecurityAuditAction> ViewActions { get; } =
        [SecurityAuditAction.RunHistoryListed, SecurityAuditAction.MemoryGraphViewed];

    /// <summary>Keeps entries whose identifier or detail contains this text (any letter case), or whose action is in <see cref="TextActions"/>.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// The actions whose name, as the reader sees it, matches <see cref="Text"/>: event names are translated by the client, so only it
    /// can match them. Ignored when <see cref="Text"/> is blank.
    /// </summary>
    public IReadOnlyCollection<SecurityAuditAction> TextActions { get; init; } = [];

    /// <summary>Whether anything besides the user narrows the trail.</summary>
    public bool NarrowsEvents
        => From is not null || Before is not null || Action is not null || ExcludeSignIns || ExcludeViews || !string.IsNullOrWhiteSpace(Text)
            || !string.IsNullOrWhiteSpace(SourceIp);

    /// <summary>Whether <paramref name="entry"/> passes every criterion (the tenant is not part of the filter).</summary>
    public bool Matches(SecurityAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!string.IsNullOrWhiteSpace(UserId) && !string.Equals(entry.UserId, UserId, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(SourceIp) && !string.Equals(entry.SourceIp, SourceIp.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (From is { } from && entry.Timestamp < from) return false;
        if (Before is { } before && entry.Timestamp >= before) return false;
        if (Action is { } action)
        {
            if (entry.Action != action) return false;
        }
        else if ((ExcludeSignIns && SignInActions.Contains(entry.Action))
            || (ExcludeViews && ViewActions.Contains(entry.Action)))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(Text)) return true;
        var text = Text.Trim();
        return entry.Identifier.Contains(text, StringComparison.OrdinalIgnoreCase)
            || entry.Detail.Contains(text, StringComparison.OrdinalIgnoreCase)
            || TextActions.Contains(entry.Action);
    }
}
