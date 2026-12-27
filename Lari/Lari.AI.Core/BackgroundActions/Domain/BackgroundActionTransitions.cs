namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>The legal status moves of a background action. Every store and service goes through <see cref="BackgroundAction"/>'s methods, which use this.</summary>
public static class BackgroundActionTransitions
{
    /// <summary>Whether the status is final (Succeeded, Failed, Rejected, Expired or Cancelled).</summary>
    public static bool IsTerminal(BackgroundActionStatus status)
        => status is BackgroundActionStatus.Succeeded
            or BackgroundActionStatus.Failed
            or BackgroundActionStatus.Rejected
            or BackgroundActionStatus.Expired
            or BackgroundActionStatus.Cancelled;

    /// <summary>Whether an action may move from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool CanTransition(BackgroundActionStatus from, BackgroundActionStatus to)
        => from switch
        {
            BackgroundActionStatus.PendingApproval => to is BackgroundActionStatus.Approved
                or BackgroundActionStatus.Rejected
                or BackgroundActionStatus.Cancelled
                or BackgroundActionStatus.Expired,
            // Approved to Failed: the executor refuses a call before it claims it (for example a corrupt payload).
            BackgroundActionStatus.Approved => to is BackgroundActionStatus.Running
                or BackgroundActionStatus.Cancelled
                or BackgroundActionStatus.Failed,
            // Running back to Approved is a retry of a retry-safe call; the other moves end the action (Cancelled once the executor
            // stopped a call whose cancellation was asked for).
            BackgroundActionStatus.Running => to is BackgroundActionStatus.Succeeded
                or BackgroundActionStatus.Failed
                or BackgroundActionStatus.Cancelled
                or BackgroundActionStatus.Approved,
            _ => false
        };
}

/// <summary>A move the state machine does not allow.</summary>
public sealed class InvalidBackgroundActionTransitionException(string actionId, BackgroundActionStatus from, BackgroundActionStatus to)
    : InvalidOperationException($"Background action {actionId} cannot move from {from} to {to}.")
{
    /// <summary>The status the action was in.</summary>
    public BackgroundActionStatus From { get; } = from;
    /// <summary>The status the move asked for.</summary>
    public BackgroundActionStatus To { get; } = to;
}
