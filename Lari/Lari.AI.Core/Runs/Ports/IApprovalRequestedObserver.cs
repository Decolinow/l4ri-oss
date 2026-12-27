using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Told when a tool call starts waiting for a person, for example to send a notice. It decides nothing, and a failure is logged and
/// never changes the run. Called only on a host with outbound webhooks registered (<c>AddLariWebhooks</c>).
/// </summary>
public interface IApprovalRequestedObserver
{
    /// <summary>The <c>ApprovalRequested</c> event of the run that holds the call.</summary>
    ValueTask OnRequestedAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default);
}
