namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>
/// Where a background action is in its life. Stored by name: only append members. See <see cref="BackgroundActionTransitions"/>
/// for the legal moves.
/// </summary>
public enum BackgroundActionStatus
{
    /// <summary>Recorded and waiting for a human decision. The agent run is not waiting.</summary>
    PendingApproval = 0,

    /// <summary>Cleared to run (approved, or the tool needs no approval) and waiting for the executor, or for its retry time.</summary>
    Approved = 1,

    /// <summary>Claimed by an executor, which holds a lease on it.</summary>
    Running = 2,

    /// <summary>The tool ran and finished successfully. Terminal.</summary>
    Succeeded = 3,

    /// <summary>The tool ran and failed. Terminal.</summary>
    Failed = 4,

    /// <summary>A human denied it. The tool never ran.</summary>
    Rejected = 5,

    /// <summary>Nobody decided before the pending expiry. The tool never ran.</summary>
    Expired = 6,

    /// <summary>Withdrawn before it started. The tool never ran.</summary>
    Cancelled = 7
}
