using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Lari.AI.Runtime.Agents.Application;

// The chat history of a run: everything since the stored summary, and a new summary once it approaches the context window.
public sealed partial class InMemoryAgentRuntime
{
    // A bound on one read of a very long conversation; the stored summary keeps a normal one far below it.
    private const int HistoryLoadLimit = 10_000;

    // A turn first reads only the newest messages: with a stored summary the older ones are covered by it and never sent. The whole
    // bounded history is read only when the window does not hold the summary and the message it covers through.
    private const int HistoryFirstWindow = 500;

    private sealed record HistoryLoadRequest(
        AgentRunId RunId,
        AgentRunRequest Run,
        AgentDefinition Agent,
        IChatClient ChatClient,
        RuntimeContextBudget Budget,
        IContextCompactor Compactor,
        ITokenCounter TokenCounter,
        string TenantId,
        string UserId,
        Guid SessionId,
        int MessageTokenBudget,
        int FixedTokens,
        AttachmentAccess Attachments,
        ToolCallCheckpoint? ResumeCheckpoint,
        bool ServerManaged = false,
        bool MidSystem = false);

    private sealed record HistoryEntry(ChatMessageRecord Record, ChatMessage Message);

    private sealed record LoadedHistory(
        List<ChatMessage> Messages, ContextCompactionRecorded? Compaction, string? CompactionMessage, ConversationSystem? System, bool Forked);

    private async ValueTask<RuntimeContextBudget> ResolveContextBudgetAsync(
        IChatClient chatClient, ChatClientMetadata? metadata, CancellationToken cancellationToken)
        => _contextOptions.Resolve(
            metadata,
            _contextOptions.ConfiguredContextTokens(metadata) is null
                ? (await _modelCatalog.FindAsync(chatClient, metadata, cancellationToken))?.ContextLength
                : null);

    // The message the newest summary covers through, when the window holds that summary.
    private static (bool HasSummary, Guid? CoveredThrough) SummaryInWindow(IReadOnlyList<ChatMessageRecord> records)
    {
        var summary = records.LastOrDefault(ChatMessageKinds.IsHistorySummary);
        if (summary is null)
        {
            return (false, null);
        }

        return summary.Metadata.TryGetValue(ChatMessageKinds.HistoryCoveredThroughKey, out var covered) && Guid.TryParse(covered, out var coveredId)
            ? (true, coveredId)
            : (true, null);
    }

    private async Task<LoadedHistory> LoadHistoryAsync(HistoryLoadRequest load, CancellationToken cancellationToken)
    {
        var records = await _messageStore!.GetHistoryAsync(
            load.SessionId, load.TenantId, HistoryFirstWindow, cancellationToken);
        if (records.Count >= HistoryFirstWindow)
        {
            var (hasSummary, coveredThrough) = SummaryInWindow(records);
            if (!hasSummary || coveredThrough is not { } anchorId)
            {
                records = await _messageStore.GetHistoryAsync(
                    load.SessionId, load.TenantId, HistoryLoadLimit, cancellationToken);
            }
            else if (!records.Any(record => record.Id == anchorId))
            {
                // The summary is in the window but the message it covers is older: read from that message on instead of the whole history.
                records = await _messageStore.GetAfterMessageAsync(
                        load.SessionId, load.TenantId, anchorId, HistoryLoadLimit, cancellationToken)
                    ?? await _messageStore.GetHistoryAsync(
                        load.SessionId, load.TenantId, HistoryLoadLimit, cancellationToken);
            }
        }

        var summaryRecord = records.LastOrDefault(ChatMessageKinds.IsHistorySummary);
        var system = load.MidSystem ? ReadConversationSystem(records) : null;
        var ordered = OrderHistoryByRun(
            records.Where(record => !ChatMessageKinds.IsHistorySummary(record)
                // The base goes in the system field; the changes are sent only after it, and only with the option on.
                && (!ChatMessageKinds.IsSystemRecord(record)
                    || (system is not null && IsKind(record, ChatMessageKinds.SystemUpdate) && record.Sequence > system.Base.Sequence))).ToArray(),
            load.RunId, load.ResumeCheckpoint);
        if (summaryRecord is not null
            && summaryRecord.Metadata.TryGetValue(ChatMessageKinds.HistoryCoveredThroughKey, out var covered)
            && Guid.TryParse(covered, out var coveredId))
        {
            // Not found: the covered messages are older than what the store still returns, so everything here is newer.
            ordered.RemoveRange(0, ordered.FindIndex(record => record.Id == coveredId) + 1);
        }

        var droppedByCap = Math.Max(0, ordered.Count - load.Budget.MaxHistoryMessages);
        // With summaries on, the messages the count cap would cut are summarized first, so a fact said in the first message is not lost.
        Guid? capBoundary = droppedByCap > 0 && _contextOptions.SummarizeHistory ? ordered[droppedByCap].Id : null;
        if (capBoundary is null)
        {
            ordered.RemoveRange(0, droppedByCap);
        }

        var entries = await BuildHistoryEntriesAsync(load, ordered, cancellationToken);
        var capCut = 0;
        var capDrop = 0;
        if (capBoundary is { } boundaryId)
        {
            var boundary = Math.Max(0, entries.FindIndex(entry => entry.Record.Id == boundaryId));
            capDrop = boundary;
            capCut = TurnStartAtOrBefore(entries, boundary);
            if (capCut <= 0)
            {
                // Nothing before the cap forms a whole turn: the oldest messages leave as they did before summaries.
                entries.RemoveRange(0, boundary);
                capCut = 0;
            }
        }

        if (summaryRecord is not null)
        {
            // Turns answered before the summary signed their reasoning against the history the summary now replaces.
            ThinkingReplay.Reset(entries
                .Where(entry => entry.Record.Sequence < summaryRecord.Sequence)
                .Select(entry => entry.Message)
                .ToArray());
        }

        var summary = summaryRecord?.Content;
        await ObservedTokenCounter.PrimeAsync(load.TokenCounter, entries.Select(entry => entry.Message).ToArray(), cancellationToken);
        var tokensBefore = load.TokenCounter.CountTokens(entries.Select(entry => entry.Message).ToArray())
            + (summary is null ? 0 : load.TokenCounter.CountTokens(summary));
        ContextCompactionRecorded? compaction = null;
        string? compactionMessage = null;
        // A summary of the runtime's would rewrite the prefix the provider's own shortening keeps.
        var overBudget = _contextOptions.SummarizeHistory && !load.ServerManaged
            && load.FixedTokens + tokensBefore > load.MessageTokenBudget * Math.Clamp(_contextOptions.HistorySummaryTriggerRatio, 0.1d, 1d);
        if (_contextOptions.SummarizeHistory && (overBudget || capCut > 0))
        {
            var summaryTokens = SummaryTokens(load);
            var cut = overBudget ? ChooseSummaryCut(load, entries, summaryTokens) : 0;
            if (capCut > cut)
            {
                cut = capCut;
                // Never inside the current run.
                var current = entries.FindIndex(entry => entry.Record.RunId == load.RunId.Value);
                if (current >= 0 && cut > current)
                {
                    cut = TurnStartAtOrBefore(entries, current);
                }
            }

            if (cut > 0 && await SummarizeAsync(load, summary, entries.GetRange(0, cut), summaryTokens, cancellationToken) is { } written)
            {
                await StoreSummaryAsync(load, written, entries[cut - 1].Record.Id, cancellationToken);
                summary = written;
                entries.RemoveRange(0, cut);
                // What the cap would have cut is in the summary now (or was dropped with the cut): count only what is still over.
                capCut = 0;
                droppedByCap = Math.Max(0, entries.Count - load.Budget.MaxHistoryMessages);
                if (droppedByCap > 0)
                {
                    entries.RemoveRange(0, droppedByCap);
                }

                ThinkingReplay.Reset(entries.Select(entry => entry.Message).ToArray());
                var tokensAfter = load.TokenCounter.CountTokens(entries.Select(entry => entry.Message).ToArray())
                    + load.TokenCounter.CountTokens(written);
                compaction = new ContextCompactionRecorded(
                    tokensBefore, tokensAfter, cut, CompactionStrategy.Summarized, Reactive: false, HistorySummarized: true);
                compactionMessage = $"Older messages of this conversation were summarized ({cut} messages): {tokensBefore} -> {tokensAfter} tokens.";
            }
        }

        else if (_contextOptions.SummarizeHistory && !load.ServerManaged
            && _contextOptions.HistorySummaryBackgroundRatio > 0d
            && load.ResumeCheckpoint is null
            && load.FixedTokens + tokensBefore > load.MessageTokenBudget * _contextOptions.HistorySummaryBackgroundRatio)
        {
            var summaryTokens = SummaryTokens(load);
            var cut = ChooseSummaryCut(load, entries, summaryTokens);
            if (cut > 0)
            {
                SummarizeInBackground(load, summary, entries.GetRange(0, cut), summaryTokens);
            }
        }

        if (capCut > 0)
        {
            // No summary could be written: the oldest messages leave as they did before summaries.
            entries.RemoveRange(0, Math.Min(entries.Count, capDrop));
            droppedByCap = capDrop;
        }

        var messages = entries.Select(entry => entry.Message).ToList();
        // The loaded window can start in the middle of a turn. Start on a user message and repair tool calls that lost their
        // result, which providers reject.
        var firstUser = messages.FindIndex(message => message.Role == ChatRole.User);
        messages = firstUser < 0 ? [] : messages.GetRange(firstUser, messages.Count - firstUser);
        var awaiting = await CallsAwaitingApprovalAsync(
            entries.Select(entry => entry.Record).ToArray(), load.RunId, load.TenantId, cancellationToken);
        messages = SanitizeLoadedHistory(messages, load.ResumeCheckpoint, awaiting);
        if (!string.IsNullOrWhiteSpace(summary))
        {
            messages.Insert(0, new ChatMessage(ChatRole.User, $"{ConversationHistorySummarizer.SummaryHeader}\n\n{summary}")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [ChatMessageKinds.MetadataKey] = ChatMessageKinds.CompactionSummary
                }
            });
        }

        // Reached only with a configured cap, or when no summary could be written and the history does not fit at all.
        await ObservedTokenCounter.PrimeAsync(load.TokenCounter, messages, cancellationToken);
        var tokensAssembled = load.TokenCounter.CountTokens(messages);
        var countAssembled = messages.Count;
        var limit = load.Budget.MaxHistoryTokens;
        if (load.FixedTokens + tokensAssembled > load.MessageTokenBudget * load.Budget.CompactionTriggerRatio)
        {
            limit = Math.Min(limit, Math.Max(128, (int)(load.MessageTokenBudget * load.Budget.CompactionTargetRatio) - load.FixedTokens));
        }

        if (tokensAssembled > limit)
        {
            var compacted = await load.Compactor.CompactAsync(
                messages, limit, load.Budget, load.TokenCounter, load.TenantId, cancellationToken);
            if (load.TokenCounter.CountTokens(compacted) < tokensAssembled)
            {
                // The kept history now follows a summary instead of the earlier turns it was signed against.
                ThinkingReplay.Reset(compacted);
                messages = compacted.ToList();
            }
        }

        var tokensKept = load.TokenCounter.CountTokens(messages);
        if (tokensKept < tokensAssembled || droppedByCap > 0)
        {
            var dropped = droppedByCap + Math.Max(0, countAssembled - messages.Count);
            compaction = new ContextCompactionRecorded(
                compaction?.TokensBefore ?? tokensAssembled, tokensKept, dropped, load.Budget.Strategy, Reactive: false,
                HistorySummarized: compaction is not null);
            compactionMessage = $"Older messages were left out of this request ({dropped} messages): {compaction.TokensBefore} -> {tokensKept} tokens.";
        }

        return new LoadedHistory(messages, compaction, compactionMessage, system,
            records.Any(record => record.RunId == load.RunId.Value && record.Metadata.ContainsKey(ChatMessageKinds.ForkedFromKey)));
    }

    private int SummaryTokens(HistoryLoadRequest load)
        => Math.Clamp(_contextOptions.HistorySummaryTokens, 64, Math.Max(64, load.MessageTokenBudget / 4));

    private async ValueTask StoreSummaryAsync(
        HistoryLoadRequest load, string summary, Guid coveredThrough, CancellationToken cancellationToken)
        => await _messageStore!.AddAsync(new ChatMessageRecord(Guid.NewGuid(), load.SessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            TenantId = load.TenantId,
            Content = summary,
            Metadata = new Dictionary<string, string>
            {
                [ChatMessageKinds.MetadataKey] = ChatMessageKinds.HistorySummary,
                [ChatMessageKinds.HistoryCoveredThroughKey] = coveredThrough.ToString()
            },
            RunId = load.RunId.Value
        }, cancellationToken);

    // One early summary per session at a time: the turns that arrive meanwhile go on with the history as it is.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Tenant, Guid Session), bool> _summarizingSessions = new();

    private void SummarizeInBackground(
        HistoryLoadRequest load, string? previousSummary, List<HistoryEntry> older, int summaryTokens)
    {
        if (!_summarizingSessions.TryAdd((load.TenantId, load.SessionId), true))
        {
            return;
        }

        // The run goes on to change its messages (reasoning reset, repairs), so the summary reads copies.
        var copies = older
            .Select(entry => entry with { Message = new ChatMessage(entry.Message.Role, entry.Message.Contents.ToList()) })
            .ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                // Not tied to the run, which may end first; the summary call has its own timeout.
                var written = await SummarizeAsync(load, previousSummary, copies, summaryTokens, CancellationToken.None);
                // A conversation deleted meanwhile must not get a new message.
                if (written is not null
                    && (_sessionStore is null
                        || await _sessionStore.GetAsync(load.SessionId, load.TenantId, CancellationToken.None) is not null))
                {
                    await StoreSummaryAsync(load, written, copies[^1].Record.Id, CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "The early conversation summary could not be written.");
            }
            finally
            {
                _summarizingSessions.TryRemove((load.TenantId, load.SessionId), out _);
            }
        });
    }

    private async Task<List<HistoryEntry>> BuildHistoryEntriesAsync(
        HistoryLoadRequest load, IReadOnlyList<ChatMessageRecord> records, CancellationToken cancellationToken)
    {
        // The history holds every long message in its canonical form (the file tools' notice); what this run's agent is told
        // about each one is decided here, from its tools and from whether the saved file still exists.
        var expiredFiles = await FindExpiredLargeInputsAsync(
            records.Where(record => record.Role == ChatRole.User && record.AIContents.Count == 0).Select(record => record.Content),
            load.TenantId, load.UserId, load.SessionId.ToString(), cancellationToken);
        var recallableMemories = new Dictionary<string, bool>(StringComparer.Ordinal);
        // Only when a stored block exists is the policy read: an agent whose automatic recall is off no longer sends blocks it was given earlier.
        var autoRecallOn = _memoryContextInjector is null
            || !records.Any(ChatMessageKinds.IsRecalledMemory)
            || await _memoryContextInjector.IsAutoRecallEnabledAsync(load.TenantId, load.Agent.Id, cancellationToken);
        var entries = new List<HistoryEntry>(records.Count);
        await LoadRecallableAnswersAsync(load.TenantId, records, recallableMemories, cancellationToken);

        // Newest first: when the attached content does not all fit, the recent turns keep theirs.
        foreach (var record in records.Reverse())
        {
            if (ChatMessageKinds.IsRecalledMemory(record)
                && record.Metadata.TryGetValue(ChatMessageKinds.MemoryScopeKey, out var blockScope)
                && !MemoryVisibility.IsVisible(blockScope, MemoryVisibility.ScopeOf(load.Agent.Id)))
            {
                // It quotes a memory private to the agent that was answering then.
                continue;
            }

            if (ChatMessageKinds.IsRecalledMemory(record) && !autoRecallOn)
            {
                // The agent has no automatic recall now: the block would reach the model without anything having asked for it.
                continue;
            }

            if (ChatMessageKinds.IsRecalledMemory(record)
                && !await IsRecalledMemoryStillRecallableAsync(record, load.TenantId, recallableMemories, cancellationToken))
            {
                // The memory the block was built from is deleted: the block must not reach the model again.
                continue;
            }

            ChatMessage message;
            if (record.AIContents.Count > 0)
            {
                message = new ChatMessage(record.Role, record.AIContents.ToList());
                if (ChatMessageKinds.IsRecalledMemory(record) && record.Metadata.TryGetValue(ChatMessageKinds.MemoryIdsKey, out var recalledIds))
                {
                    message.AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageKinds.MemoryIdsKey] = recalledIds };
                }
            }
            else if (ChatMessageKinds.IsContextBlock(record))
            {
                // Resent exactly as it was shown to the model; its images are attached again once the request is assembled.
                message = new ChatMessage(record.Role, record.Content);
                if (record.Metadata.TryGetValue(ChatMessageKinds.MediaImageIdsKey, out var imageIds))
                {
                    message.AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        [ChatMessageKinds.MediaImageIdsKey] = imageIds
                    };
                }

                foreach (var key in new[] { ChatMessageKinds.SystemKeyKey, ChatMessageKinds.SystemEffortKey })
                {
                    if (record.Metadata.TryGetValue(key, out var value))
                    {
                        (message.AdditionalProperties ??= new AdditionalPropertiesDictionary())[key] = value;
                    }
                }

                if (ChatMessageKinds.IsRecalledMemory(record) && record.Metadata.TryGetValue(ChatMessageKinds.MemoryIdsKey, out var memoryIds))
                {
                    (message.AdditionalProperties ??= new AdditionalPropertiesDictionary())[ChatMessageKinds.MemoryIdsKey] = memoryIds;
                }
            }
            else
            {
                message = new ChatMessage(
                    record.Role,
                    record.Role == ChatRole.User && record.Content is { } stored
                        ? await AdaptAttachmentsAsync(
                            stored, load.Attachments, expiredFiles, load.TenantId, load.UserId, load.SessionId.ToString(), cancellationToken)
                        : record.Content);
            }

            entries.Add(new HistoryEntry(record, message));
        }

        entries.Reverse();
        MemoryToolResultTombstone.HideOtherAgents(
            entries.Select(entry => entry.Message).ToList(), MemoryVisibility.ScopeOf(load.Agent.Id));
        await HideDeletedMemoryToolResultsAsync(load.TenantId, entries, recallableMemories, cancellationToken);
        return entries;
    }

    /// <summary>
    /// Asks once which of the memories that the history quotes (recalled blocks and memory tool results) were deleted, and keeps the
    /// answers, so that the checks below do not look up one memory at a time.
    /// </summary>
    private async Task LoadRecallableAnswersAsync(
        string tenantId,
        IReadOnlyList<ChatMessageRecord> records,
        Dictionary<string, bool> answers,
        CancellationToken cancellationToken)
    {
        if (_memoryContextInjector is null)
        {
            return;
        }

        var ids = records
            .Where(ChatMessageKinds.IsRecalledMemory)
            .SelectMany(record => ChatMessageKinds.MemoryIds(record))
            .Concat(records
                .SelectMany(record => record.AIContents.OfType<FunctionResultContent>())
                .SelectMany(result => MemoryToolResultTombstone.MemoryIdsOf(result.Result)))
            .Where(memoryId => !answers.ContainsKey(memoryId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        var deleted = (await _memoryContextInjector.GetDeletedMemoryIdsAsync(tenantId, ids, cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var memoryId in ids)
        {
            answers[memoryId] = !deleted.Contains(memoryId);
        }
    }

    /// <summary>
    /// The results of <c>search_memory</c> and <c>save_memory</c> in the stored history quote memories. One that quotes a memory that is
    /// deleted now is replaced by a placeholder, so the deleted text does not reach the model again.
    /// </summary>
    private async Task HideDeletedMemoryToolResultsAsync(
        string tenantId,
        List<HistoryEntry> entries,
        Dictionary<string, bool> answers,
        CancellationToken cancellationToken)
    {
        if (_memoryContextInjector is null)
        {
            return;
        }

        await MemoryToolResultTombstone.ApplyAsync(
            entries.Select(entry => entry.Message).ToList(),
            async memoryId =>
            {
                if (!answers.TryGetValue(memoryId, out var recallable))
                {
                    recallable = await _memoryContextInjector.AreStillRecallableAsync(tenantId, [memoryId], cancellationToken);
                    answers[memoryId] = recallable;
                }

                return recallable;
            },
            cancellationToken);
    }

    /// <summary>
    /// The messages a session summary is made from. The summary is shared by every agent of the session, so no memory tool result
    /// that quotes a private memory goes into it. Copies, so the history of the run keeps its own contents.
    /// </summary>
    private static ChatMessage[] ForSummary(IEnumerable<ChatMessage> messages)
    {
        var copies = messages
            .Select(message => new ChatMessage(message.Role, message.Contents.ToList()) { AdditionalProperties = message.AdditionalProperties })
            .ToArray();
        MemoryToolResultTombstone.HideOtherAgents(copies, readerScope: null);
        return copies;
    }

    /// <summary>The index of the user message that opens the turn holding <paramref name="index"/>, or 0 when no whole turn precedes it.</summary>
    private static int TurnStartAtOrBefore(List<HistoryEntry> entries, int index)
    {
        var start = 0;
        for (var position = 0; position <= Math.Min(index, entries.Count - 1); position++)
        {
            if (entries[position].Record.Role == ChatRole.User
                && (position == 0 || !ChatMessageKinds.IsContextBlock(entries[position - 1].Record)))
            {
                start = position;
            }
        }

        return start;
    }

    /// <summary>
    /// How many of the oldest entries the new summary covers: everything before the recent turns that stay verbatim. The cut is
    /// always at the start of a turn and never inside the current run.
    /// </summary>
    private int ChooseSummaryCut(HistoryLoadRequest load, List<HistoryEntry> entries, int summaryTokens)
    {
        var turns = new List<int>();
        for (var index = 0; index < entries.Count; index++)
        {
            // The recalled memory and media blocks stored before a user message belong to its turn.
            if (entries[index].Record.Role == ChatRole.User
                && (index == 0 || !ChatMessageKinds.IsContextBlock(entries[index - 1].Record)))
            {
                turns.Add(index);
            }
        }

        var room = load.MessageTokenBudget - load.FixedTokens - summaryTokens;
        var keep = Math.Min(room, (int)(load.MessageTokenBudget * Math.Clamp(_contextOptions.HistoryKeepRatio, 0d, 0.9d)));
        var cut = entries.Count;
        var kept = 0;
        for (var turn = turns.Count - 1; turn >= 0; turn--)
        {
            var start = turns[turn];
            kept += load.TokenCounter.CountTokens(
                entries.Skip(start).Take(cut - start).Select(entry => entry.Message).ToArray());
            // The newest turn stays whenever it fits at all.
            if (kept > (turn == turns.Count - 1 ? room : keep))
            {
                break;
            }

            cut = start;
        }

        var current = entries.FindIndex(entry => entry.Record.RunId == load.RunId.Value);
        if (current >= 0 && cut > current)
        {
            cut = turns.LastOrDefault(start => start <= current);
        }

        return cut;
    }

    private async Task<string?> SummarizeAsync(
        HistoryLoadRequest load,
        string? previousSummary,
        IReadOnlyList<HistoryEntry> older,
        int summaryTokens,
        CancellationToken cancellationToken)
    {
        var client = load.ChatClient;
        var modelId = load.Agent.ModelId;
        var budget = load.Budget;
        if (!string.IsNullOrWhiteSpace(budget.SummarizationChatClientName))
        {
            try
            {
                if (await _chatClientProvider.GetClientAsync(
                        budget.SummarizationChatClientName, load.TenantId, cancellationToken) is { } summarizer)
                {
                    client = summarizer;
                    modelId = null;
                    budget = await ResolveContextBudgetAsync(
                        summarizer, summarizer.GetService<ChatClientMetadata>(), cancellationToken);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(exception, "The summarization client could not be created; the model of the run summarizes.");
            }
        }

        using (ModelCallUsageScope.Begin(new ModelCallAttribution(
            load.TenantId, load.UserId, load.SessionId.ToString(), load.RunId.Value.ToString(), load.Agent.Id.Value.ToString(), "context",
            RootRunId: load.Run.RootRunId?.Value.ToString(), AgentName: load.Agent.Name, BrandId: load.Run.BrandId)))
        {
            var summary = await _historySummarizer.SummarizeAsync(
                client,
                modelId,
                previousSummary,
                ForSummary(older.Where(entry => !ChatMessageKinds.IsSystemRecord(entry.Record) && !ChatMessageKinds.IsRecalledMemory(entry.Record) && !ChatMessageKinds.IsTimeContext(entry.Record) && !ChatMessageKinds.IsTurnFacts(entry.Record) && !ChatMessageKinds.IsSpokenReply(entry.Record) && !ChatMessageKinds.IsRequestContext(entry.Record)).Select(entry => entry.Message)),
                (int)Math.Min(int.MaxValue / 2, budget.InputTokenBudget * 0.7d * budget.CharactersPerToken),
                summaryTokens,
                budget.CharactersPerToken,
                // Room above the summary itself for a model that thinks before it answers, where the window has it.
                Math.Min(summaryTokens * 2 + 2_000, Math.Max(summaryTokens, budget.InputTokenBudget / 4)),
                _contextOptions.HistorySummaryTimeout,
                cancellationToken,
                load.TenantId);
            return await GuardSummaryAsync(summary, load.TenantId, load.Agent.Id.Value.ToString(), cancellationToken);
        }
    }
    // The calls of earlier runs of the conversation that have no result because a person has not decided them yet.
    private async ValueTask<HashSet<string>> CallsAwaitingApprovalAsync(
        IReadOnlyList<ChatMessageRecord> records, AgentRunId current, string tenantId, CancellationToken cancellationToken)
    {
        var answered = records.SelectMany(record => record.AIContents.OfType<FunctionResultContent>())
            .Select(result => result.CallId)
            .ToHashSet(StringComparer.Ordinal);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in records.Where(record => record.RunId is { } id && id != current.Value).GroupBy(record => record.RunId!.Value))
        {
            var open = group.SelectMany(record => record.AIContents.OfType<FunctionCallContent>())
                .Select(call => call.CallId)
                .Where(id => !answered.Contains(id))
                .ToArray();
            if (open.Length > 0
                && (await _runStore.GetAsync(new AgentRunId(group.Key), tenantId, cancellationToken))?.State == AgentRunState.WaitingForApproval)
            {
                waiting.UnionWith(open);
            }
        }

        return waiting;
    }

}
