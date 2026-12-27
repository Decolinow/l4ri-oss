using Lari.AI.Core.BackgroundActions.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Told when a background action starts waiting for a person and when it stops waiting, for example to send and withdraw a notice.
/// It decides nothing, and a failure is logged and never changes the action.
/// </summary>
public interface IBackgroundApprovalObserver
{
    /// <summary>A new action waits for a decision; a replayed request is not told again.</summary>
    ValueTask OnRequestedAsync(BackgroundAction action, CancellationToken cancellationToken = default);

    /// <summary>An action that needed a decision was approved, denied, cancelled or expired.</summary>
    ValueTask OnClosedAsync(BackgroundAction action, CancellationToken cancellationToken = default);
}
