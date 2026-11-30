using Lari.AI.Core.BackgroundActions.Domain;

namespace Lari.AI.Core.BackgroundActions.Ports;

/// <summary>The bounds <see cref="IBackgroundActionStore.CreateWithinLimitsAsync"/> enforces atomically with the insert.</summary>
/// <param name="ActiveStatuses">The statuses that count as queued or running.</param>
/// <param name="MaxActivePerUser">Refuse when the user already has this many active actions.</param>
/// <param name="MaxActivePerTenant">Refuse when the tenant already has this many active actions.</param>
/// <param name="MaxPendingPerUser">Refuse when the user already has this many actions waiting for approval; null when the new action needs no approval.</param>
public sealed record BackgroundActionLimits(
    IReadOnlyList<BackgroundActionStatus> ActiveStatuses,
    int MaxActivePerUser,
    int MaxActivePerTenant,
    int? MaxPendingPerUser);

/// <summary>The limit that refused a background action.</summary>
public enum BackgroundActionLimit
{
    /// <summary>No limit refused the action.</summary>
    None,
    /// <summary>The user has too many active actions.</summary>
    ActivePerUser,
    /// <summary>The tenant has too many active actions.</summary>
    ActivePerTenant,
    /// <summary>The user has too many actions waiting for approval.</summary>
    PendingPerUser
}

/// <summary>The outcome of <see cref="IBackgroundActionStore.CreateWithinLimitsAsync"/>: the stored action (or the one that replayed), whether it was created, and the limit that refused it.</summary>
public sealed record BackgroundActionAdmission(BackgroundAction Action, bool Created, BackgroundActionLimit Refused);
