namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>
/// The one order in which an executor claims approved actions, the same in every store: by the time the action became due (a retry's
/// <see cref="BackgroundAction.NextAttemptAt"/>, else its approval time <see cref="BackgroundAction.DecidedAt"/>, else its request
/// time), then by id in ordinal order. An action that waited for a person is queued from the moment it was approved, not from the moment
/// the model asked.
/// </summary>
public static class BackgroundActionOrdering
{
    /// <summary>When the action became (or becomes) due: <c>NextAttemptAt ?? DecidedAt ?? RequestedAt</c>.</summary>
    public static DateTimeOffset DueAt(BackgroundAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.NextAttemptAt ?? action.DecidedAt ?? action.RequestedAt;
    }

    /// <summary>Orders actions by <see cref="DueAt"/>, then by id (ordinal).</summary>
    public static IOrderedEnumerable<BackgroundAction> ClaimOrder(IEnumerable<BackgroundAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        return actions.OrderBy(DueAt).ThenBy(action => action.Id, StringComparer.Ordinal);
    }
}
