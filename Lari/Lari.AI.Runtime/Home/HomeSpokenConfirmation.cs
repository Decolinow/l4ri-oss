using Lari.AI.Core.Voice.Links;

namespace Lari.AI.Runtime.Home;

/// <summary>
/// Says whether a medium risk action is waiting for this person's yes. It runs nothing: the channel then sends the yes as the
/// person's own message, and <see cref="HomeTools"/> checks it and uses the question up. High risk actions never wait here.
/// </summary>
internal sealed class HomeSpokenConfirmation(HomeActionGuard guard) : ISpokenConfirmation
{
    public ValueTask<bool> ConfirmAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(!string.IsNullOrEmpty(userId) && guard.HasPending(tenantId, userId, sessionId));

    public ValueTask<string?> QuestionAsync(
        string tenantId, string userId, string sessionId, Guid runId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(guard.Question(tenantId, userId, sessionId, runId.ToString("N")));

    public ValueTask WithdrawAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
    {
        guard.Withdraw(tenantId, userId, sessionId);
        return ValueTask.CompletedTask;
    }
}
