namespace Lari.AI.Channels.Ports;

/// <summary>
/// Controls whether automation may respond on a channel conversation and
/// lets a human agent take over (handoff). Automation stops while a
/// conversation is in a non-bot mode.
/// </summary>
public interface IHumanHandoffService
{
    /// <summary>Tells whether automation may respond on a conversation.</summary>
    /// <param name="conversationId">The channel conversation id.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><c>true</c> when no human handoff is active.</returns>
    Task<bool> IsAutomationEnabledAsync(
        Guid conversationId,
        CancellationToken cancellationToken);

    /// <summary>Hands a conversation over to a human agent, which disables automation until it is resumed.</summary>
    /// <param name="conversationId">The channel conversation id.</param>
    /// <param name="reason">Why the handoff was requested.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task RequestHandoffAsync(
        Guid conversationId,
        string reason,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns a conversation to bot mode (human handoff completed), so
    /// automation may respond again. The caller is responsible for providing
    /// the human interaction summary to the agent context.
    /// </summary>
    Task ResumeAutomationAsync(
        Guid conversationId,
        CancellationToken cancellationToken);
}
