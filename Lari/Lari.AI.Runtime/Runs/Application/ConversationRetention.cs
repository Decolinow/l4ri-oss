using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Removes the conversations of a tenant whose last message is older than a cutoff, with their runs, saved long messages and CLI
/// session state. A pinned conversation is kept, and so is one with an active run or a run that finished after the cutoff. Without
/// both the session store and the message store nothing is removed.
/// </summary>
public sealed class ConversationRetention(
    IChatSessionStore? sessions = null,
    IChatMessageStore? messages = null,
    RunSessionCleanup? runs = null,
    ILargeInputStore? largeInputs = null,
    CliSessionCleanup? cliSessions = null,
    ILogger<ConversationRetention>? logger = null,
    IRunStore? runStore = null)
{
    /// <summary>Removes the expired conversations of one tenant and returns how many were removed.</summary>
    public async Task<int> SweepTenantAsync(string tenantId, DateTimeOffset cutoff, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (sessions is null || messages is null)
        {
            return 0;
        }

        var removed = 0;
        Core.Billing.Domain.UsagePageCursor? cursor = null;
        while (true)
        {
            var page = await sessions.ListPageAsync(tenantId, null, cutoff, cursor, pageSize, cancellationToken).ConfigureAwait(false);
            foreach (var session in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await IsExpiredAsync(session, tenantId, cutoff, cancellationToken).ConfigureAwait(false))
                    {
                        await DeleteAsync(session, tenantId, cancellationToken).ConfigureAwait(false);
                        removed++;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger?.LogWarning(exception, "Could not remove the expired conversation {SessionId}.", session.Id);
                }
            }

            if (page.Count < pageSize)
            {
                return removed;
            }

            cursor = new Core.Billing.Domain.UsagePageCursor(page[^1].CreatedAt, page[^1].Id);
        }
    }

    private async Task<bool> IsExpiredAsync(ChatSession session, string tenantId, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        if (session.TenantId != tenantId || session.PinnedAt is not null || session.CreatedAt >= cutoff)
        {
            return false;
        }

        var newest = await messages!.GetHistoryAsync(session.Id, tenantId, 1, cancellationToken).ConfigureAwait(false);
        if (newest.Count > 0 && newest[^1].CreatedAt >= cutoff)
        {
            return false;
        }

        // A run can use the conversation without writing a message: waiting for an approval, or started with the session id only.
        if (runStore is not null)
        {
            foreach (var runId in await runStore.ListRunIdsBySessionAsync(tenantId, session.Id.ToString(), cancellationToken).ConfigureAwait(false))
            {
                var run = await runStore.GetAsync(runId, tenantId, cancellationToken).ConfigureAwait(false);
                if (run is not null && (!AgentRunTransitions.IsTerminal(run.State) || (run.CompletedAt ?? run.CreatedAt) >= cutoff))
                {
                    return false;
                }
            }
        }

        // The page was read before the conversations ahead of this one were removed: it can have been pinned since.
        var current = await sessions!.GetAsync(session.Id, tenantId, cancellationToken).ConfigureAwait(false);
        return current is { PinnedAt: null };
    }

    // The conversation record goes last: while it exists, the next sweep finds it again and retries what failed.
    private async Task DeleteAsync(ChatSession session, string tenantId, CancellationToken cancellationToken)
    {
        var key = session.Id.ToString();
        if (largeInputs is not null && !string.IsNullOrEmpty(session.UserId))
        {
            await largeInputs.DeleteSessionAsync(tenantId, session.UserId, key, cancellationToken).ConfigureAwait(false);
        }

        if (runs is not null) await runs.DeleteSessionAsync(tenantId, key, cancellationToken).ConfigureAwait(false);
        if (cliSessions is not null) await cliSessions.ForgetAsync(tenantId, key, cancellationToken).ConfigureAwait(false);
        await sessions!.DeleteAsync(session.Id, tenantId, cancellationToken).ConfigureAwait(false);
    }
}
