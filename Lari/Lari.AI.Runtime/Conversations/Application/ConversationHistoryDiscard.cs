using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Conversations.Application;

/// <summary>What a discard removed from a conversation.</summary>
/// <param name="Messages">The stored messages that were removed, context blocks of the turns included.</param>
/// <param name="Runs">The runs whose records were removed, delegated child runs included.</param>
public sealed record ConversationDiscardResult(int Messages, int Runs);

/// <summary>
/// Discards the end of a conversation so that it can be asked again or changed: an answer, or a turn, and everything after it. What goes
/// with the messages: the records of their runs (steps, checkpoints, artifact records, events and runs, delegated child runs included),
/// the saved long messages, the ratings and the skills activated by them, and the CLI session, which holds the whole conversation and is
/// built again from the stored history. The usage ledger and the usage totals of the session stay, and so do uploaded files and media.
/// The caller decides who may discard and makes sure that no run of the conversation is working.
/// </summary>
public sealed class ConversationHistoryDiscard(
    IChatSessionStore sessions,
    IChatMessageStore messages,
    IRunStore? runs = null,
    RunSessionCleanup? runCleanup = null,
    ILargeInputStore? largeInputs = null,
    CliSessionCleanup? cliSessions = null)
{
    /// <summary>
    /// Discards from <paramref name="messageId"/> or from the turn of <paramref name="runId"/>; give exactly one. A user message, or a run,
    /// discards its whole turn and what follows. An answer discards everything after the question it answers, which is kept.
    /// </summary>
    /// <returns>What was removed; <c>null</c> when the session holds no such message or run.</returns>
    /// <exception cref="NotSupportedException">The message store of the host cannot delete messages.</exception>
    public async Task<ConversationDiscardResult?> DiscardAsync(
        ChatSession session, Guid? messageId, Guid? runId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (messageId.HasValue == runId.HasValue)
        {
            throw new ArgumentException("Give either a message or a run.", nameof(messageId));
        }

        var tenantId = session.TenantId;
        var sessionKey = session.Id.ToString();
        var history = await messages.GetHistoryAsync(session.Id, tenantId, IChatMessageStore.DefaultReadWindow, cancellationToken);
        var sessionRuns = await LoadRunsAsync(tenantId, sessionKey, cancellationToken);

        var start = messageId is { } id ? StartOfMessage(history, id) : StartOfRun(history, sessionRuns, runId!.Value);
        if (start < 0)
        {
            return null;
        }

        var removed = history.Skip(start).ToArray();
        var kept = history.Take(start).ToArray();
        var from = removed.Length > 0
            ? removed[0].CreatedAt
            : sessionRuns.FirstOrDefault(run => run.Id.Value == runId)?.CreatedAt ?? DateTimeOffset.MaxValue;

        // The runs that wrote what goes, those started since (a run that failed may have stored nothing) and their delegated runs.
        var discarded = removed.Where(message => message.RunId is not null).Select(message => message.RunId!.Value).ToHashSet();
        if (runId is { } asked) discarded.Add(asked);
        discarded.UnionWith(sessionRuns.Where(run => run.ParentRunId is null && run.CreatedAt >= from).Select(run => run.Id.Value));
        while (sessionRuns.Count(run => run.ParentRunId is { } parent && discarded.Contains(parent.Value) && discarded.Add(run.Id.Value)) > 0)
        {
        }

        var runIds = discarded.Select(value => new AgentRunId(value)).ToArray();
        // The messages go last: if something before them fails, the same request can be sent again.
        if (runCleanup is not null && runIds.Length > 0)
        {
            await runCleanup.DeleteRunsAsync(tenantId, runIds, cancellationToken);
        }

        if (largeInputs is not null)
        {
            var stillUsed = kept.SelectMany(message => LargeInputNotice.FileIds(message.Content)).ToHashSet(StringComparer.Ordinal);
            foreach (var fileId in removed.SelectMany(message => LargeInputNotice.FileIds(message.Content)).Distinct(StringComparer.Ordinal))
            {
                if (!stillUsed.Contains(fileId))
                {
                    await largeInputs.DeleteAsync(fileId, tenantId, session.UserId ?? string.Empty, sessionKey, cancellationToken);
                }
            }
        }

        foreach (var rated in discarded.Where(value => session.FeedbackFor(value) is not null))
        {
            await sessions.SetAnswerFeedbackAsync(session.Id, tenantId, rated, null, cancellationToken);
        }

        foreach (var agent in session.ActiveSkills.Where(skill => skill.ActivatedAt >= from).GroupBy(skill => skill.AgentId))
        {
            await sessions.RemoveActiveSkillsAsync(session.Id, tenantId, agent.Key, agent.Select(skill => skill.SkillKey).ToArray(), cancellationToken);
        }

        if (cliSessions is not null)
        {
            await cliSessions.ForgetAsync(tenantId, sessionKey, cancellationToken);
        }

        var count = removed.Length == 0
            ? 0
            : await messages.DeleteMessagesAsync(session.Id, tenantId, removed.Select(message => message.Id).ToArray(), cancellationToken);
        return new ConversationDiscardResult(count, runIds.Length);
    }

    private async Task<List<AgentRun>> LoadRunsAsync(string tenantId, string sessionKey, CancellationToken cancellationToken)
    {
        var found = new List<AgentRun>();
        if (runs is null) return found;
        foreach (var id in await runs.ListRunIdsBySessionAsync(tenantId, sessionKey, cancellationToken))
        {
            if (await runs.GetAsync(id, tenantId, cancellationToken) is { } run) found.Add(run);
        }

        return found;
    }

    private static int StartOfMessage(IReadOnlyList<ChatMessageRecord> history, Guid messageId)
    {
        var index = IndexOf(history, message => message.Id == messageId && !ChatMessageKinds.IsContextBlock(message));
        if (index < 0) return -1;
        if (history[index].Role == ChatRole.User)
        {
            return WithContextBlocks(history, index);
        }

        // An answer: everything after the question it answers. A message with no question before it (a published result) goes from itself.
        for (var question = index - 1; question >= 0; question--)
        {
            if (history[question].Role == ChatRole.User && !ChatMessageKinds.IsContextBlock(history[question]))
            {
                return question + 1;
            }
        }

        return index;
    }

    private static int StartOfRun(IReadOnlyList<ChatMessageRecord> history, IReadOnlyList<AgentRun> sessionRuns, Guid runId)
    {
        var index = IndexOf(history, message => message.RunId == runId);
        if (index >= 0) return index;

        // A run of this conversation that stored no message: from what was written since it started.
        var run = sessionRuns.FirstOrDefault(candidate => candidate.Id.Value == runId);
        if (run is null) return -1;
        var later = IndexOf(history, message => message.CreatedAt >= run.CreatedAt);
        return later < 0 ? history.Count : later;
    }

    // The blocks the model saw before a question (recalled memory, time, media references, summary) belong to its turn.
    private static int WithContextBlocks(IReadOnlyList<ChatMessageRecord> history, int question)
    {
        var start = question;
        while (start > 0 && ChatMessageKinds.IsContextBlock(history[start - 1]) && history[start - 1].RunId == history[question].RunId)
        {
            start--;
        }

        return start;
    }

    private static int IndexOf(IReadOnlyList<ChatMessageRecord> history, Func<ChatMessageRecord, bool> match)
    {
        for (var index = 0; index < history.Count; index++)
        {
            if (match(history[index])) return index;
        }

        return -1;
    }
}
