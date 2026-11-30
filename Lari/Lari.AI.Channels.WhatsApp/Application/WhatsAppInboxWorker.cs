using System.Text;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Deterministic worker pipeline: pull unprocessed inbox
/// payloads, normalize, deduplicate at the event level, apply a per-conversation
/// aggregation window, run the agent once per conversation through
/// <see cref="IAgentRuntime"/>, and enqueue the aggregated response into the
/// outbox. Status updates are applied to the outbox via
/// <see cref="WhatsAppStatusProcessor"/>. Human handoff: an explicit user
/// command requests a handoff, and a conversation with an active handoff never
/// runs the agent. Agent output is never streamed to the channel per token — it is aggregated and sent in one or a few WhatsApp-sized
/// messages. Runs are bounded by <c>AgentRunTimeout</c> and failed/approval
/// runs surface deterministic fallback messages. Inbound media is
/// downloaded and stored under an internal reference before the run.
/// </summary>
public sealed class WhatsAppInboxWorker(
    IWhatsAppInboxStore inbox,
    IChannelInboundNormalizer normalizer,
    IWhatsAppProcessedEventStore processedEvents,
    IChannelConversationResolver conversationResolver,
    IHumanHandoffService handoffService,
    IChannelOutboxStore outbox,
    WhatsAppStatusProcessor statusProcessor,
    IAgentRuntime agentRuntime,
    WhatsAppMediaDownloader mediaDownloader,
    IOptions<WhatsAppOptions> options,
    TimeProvider clock,
    IEnumerable<IChannelActivityObserver>? activityObservers = null)
{
    /// <summary>Channel name (<c>whatsapp</c>) used for this worker's conversations and events.</summary>
    public const string ChannelName = "whatsapp";

    private readonly IWhatsAppInboxStore _inbox = inbox;
    private readonly IChannelInboundNormalizer _normalizer = normalizer;
    private readonly IWhatsAppProcessedEventStore _processedEvents = processedEvents;
    private readonly IChannelConversationResolver _conversationResolver = conversationResolver;
    private readonly IHumanHandoffService _handoffService = handoffService;
    private readonly IChannelOutboxStore _outbox = outbox;
    private readonly WhatsAppStatusProcessor _statusProcessor = statusProcessor;
    private readonly IAgentRuntime _agentRuntime = agentRuntime;
    private readonly WhatsAppMediaDownloader _mediaDownloader = mediaDownloader;
    private readonly WhatsAppOptions _options = options.Value;
    private readonly TimeProvider _clock = clock;
    private readonly IReadOnlyList<IChannelActivityObserver> _activityObservers =
        activityObservers?.ToArray() ?? [];

    /// <summary>
    /// Processes one batch of unprocessed inbox payloads; returns the number
    /// of payloads that reached a terminal state (processed or failed).
    /// Payloads whose conversation is still inside the debounce window are
    /// released (their events never marked) and not counted.
    /// </summary>
    public async Task<int> ProcessInboxAsync(int maxBatchSize, CancellationToken cancellationToken)
    {
        var payloads = await _inbox.GetUnprocessedAsync(
            maxBatchSize,
            _options.InboxMaxAttempts,
            cancellationToken);
        if (payloads.Count == 0)
        {
            return 0;
        }

        var failed = new HashSet<string>(StringComparer.Ordinal);
        var released = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            // Phase 1 — normalize (parse only; nothing is marked yet, so a
            // deferred payload keeps its events for a later batch).
            var eventsByPayload = new Dictionary<string, List<InboundChannelEvent>>(StringComparer.Ordinal);
            foreach (var stored in payloads)
            {
                try
                {
                    var events = await _normalizer.NormalizeAsync(stored.Payload, cancellationToken);
                    eventsByPayload[stored.PayloadHash] = events.ToList();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    failed.Add(stored.PayloadHash);
                }
            }

            var allMessagesByPayload = MessageViews(eventsByPayload);

            // Phase 2 — apply the per-conversation aggregation window:
            // conversations whose latest message is still inside the window are
            // deferred by releasing their payloads before any event is marked.
            var allGroups = GroupMessages(allMessagesByPayload);
            foreach (var (_, messages) in allGroups)
            {
                var ordered = messages
                    .Select(x => x.Message)
                    .OrderBy(m => m.OccurredAt)
                    .ToList();

                var bypassesDebounce = ordered.Any(m =>
                    m.Type is ChannelMessageType.Interactive or ChannelMessageType.Button);
                var latest = ordered[^1].OccurredAt;

                if (!bypassesDebounce && latest + _options.DebounceWindow > _clock.GetUtcNow())
                {
                    foreach (var (_, hash) in messages)
                    {
                        released.Add(hash);
                    }
                }
            }

            // Phase 3 — deduplicate, but commit only status events now. Status
            // updates are terminal (they are applied to the outbox and the
            // payload is done); message events are deferred so a failed agent
            // run keeps them uncommitted and the retry re-runs the agent
            // instead of dropping the customer's message.
            var statusUpdates = new List<ChannelStatusUpdate>();
            var acceptedMessagesByPayload = new Dictionary<string, List<InboundChannelMessage>>(StringComparer.Ordinal);
            var seenMessageKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (hash, events) in eventsByPayload)
            {
                if (failed.Contains(hash) || released.Contains(hash))
                {
                    continue;
                }

                var accepted = new List<InboundChannelEvent>();
                foreach (var channelEvent in events)
                {
                    if (channelEvent.IsStatusUpdate)
                    {
                        if (await _processedEvents.TryMarkAsync(WhatsAppEventKey.For(channelEvent), cancellationToken))
                        {
                            accepted.Add(channelEvent);
                        }
                    }
                    else if (seenMessageKeys.Add(WhatsAppEventKey.For(channelEvent))
                             && !await _processedEvents.IsMarkedAsync(WhatsAppEventKey.For(channelEvent), cancellationToken))
                    {
                        accepted.Add(channelEvent);
                    }
                }

                statusUpdates.AddRange(accepted
                    .Where(e => e.IsStatusUpdate)
                    .Select(e => e.StatusUpdate!));

                var messages = accepted
                    .Where(e => e.IsMessage)
                    .Select(e => e.Message!)
                    .ToList();
                if (messages.Count > 0)
                {
                    acceptedMessagesByPayload[hash] = messages;
                }
            }

            if (statusUpdates.Count > 0)
            {
                await _statusProcessor.ProcessAsync(statusUpdates, cancellationToken);
            }

            // Phase 4 — run the agent once per conversation that is due now.
            // Only after a successful run (or a terminal no-run outcome) are
            // the message events committed, so a transient run failure keeps
            // the payload retryable with its messages intact.
            foreach (var (_, messages) in GroupMessages(acceptedMessagesByPayload))
            {
                var hashes = messages.Select(x => x.PayloadHash).Distinct(StringComparer.Ordinal).ToArray();

                try
                {
                    await ProcessConversationAsync(messages, cancellationToken);

                    foreach (var hash in hashes)
                    {
                        await CommitMessageEventsAsync(eventsByPayload[hash], cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    foreach (var hash in hashes)
                    {
                        failed.Add(hash);
                    }
                }
            }

            // Phase 5 — finalize each claimed payload.
            var terminal = 0;
            foreach (var stored in payloads)
            {
                if (failed.Contains(stored.PayloadHash))
                {
                    await _inbox.MarkFailedAsync(stored.PayloadHash, "Worker processing failed.", cancellationToken);
                    terminal++;
                }
                else if (released.Contains(stored.PayloadHash))
                {
                    await _inbox.ReleaseAsync(stored.PayloadHash, cancellationToken);
                }
                else
                {
                    await _inbox.MarkProcessedAsync(stored.PayloadHash, cancellationToken);
                    terminal++;
                }
            }

            return terminal;
        }
        finally
        {
            // Never strand a claim: if the batch throws between the claim and
            // finalization, release every payload so it stays eligible for a
            // later batch instead of being stuck in-flight until restart.
            foreach (var stored in payloads)
            {
                await _inbox.ReleaseAsync(stored.PayloadHash, CancellationToken.None);
            }
        }
    }

    private async Task CommitMessageEventsAsync(
        IReadOnlyCollection<InboundChannelEvent> events,
        CancellationToken cancellationToken)
    {
        foreach (var channelEvent in events)
        {
            if (channelEvent.IsMessage)
            {
                await _processedEvents.TryMarkAsync(WhatsAppEventKey.For(channelEvent), cancellationToken);
            }
        }
    }

    private static Dictionary<string, List<InboundChannelMessage>> MessageViews(
        IReadOnlyDictionary<string, List<InboundChannelEvent>> eventsByPayload)
    {
        var messagesByPayload = new Dictionary<string, List<InboundChannelMessage>>(StringComparer.Ordinal);

        foreach (var (hash, events) in eventsByPayload)
        {
            var messages = events
                .Where(e => e.IsMessage)
                .Select(e => e.Message!)
                .ToList();
            if (messages.Count > 0)
            {
                messagesByPayload[hash] = messages;
            }
        }

        return messagesByPayload;
    }

    private static Dictionary<ConversationKey, List<(InboundChannelMessage Message, string PayloadHash)>> GroupMessages(
        IReadOnlyDictionary<string, List<InboundChannelMessage>> messagesByPayload)
    {
        var groups = new Dictionary<ConversationKey, List<(InboundChannelMessage Message, string PayloadHash)>>();

        foreach (var (hash, messages) in messagesByPayload)
        {
            foreach (var message in messages)
            {
                var key = ConversationKey.For(message);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                }

                list.Add((message, hash));
            }
        }

        return groups;
    }

    private async Task ProcessConversationAsync(
        IReadOnlyList<(InboundChannelMessage Message, string PayloadHash)> messages,
        CancellationToken cancellationToken)
    {
        var ordered = messages
            .Select(x => x.Message)
            .OrderBy(m => m.OccurredAt)
            .ToList();
        var first = ordered[0];
        var conversation = await _conversationResolver.ResolveAsync(first, cancellationToken);

        foreach (var message in ordered)
        {
            await NotifyActivityObserversAsync(
                new ChannelActivityObservation(
                    conversation.TenantId,
                    message.Channel,
                    message.ChannelAccountId,
                    message.ExternalConversationId,
                    message.ExternalMessageId,
                    message.SenderId,
                    message.SenderName,
                    message.Text,
                    message.OccurredAt,
                    IsInbound: true,
                    message.ReplyToExternalMessageId),
                cancellationToken);
        }

        // A new customer message reopens the 24-hour service window.
        // Refresh the window snapshot on held outbox entries so a previously
        // held response becomes deliverable instead of being re-held forever.
        if (conversation.CustomerServiceWindowExpiresAt is { } windowExpiresAt)
        {
            await _outbox.RefreshServiceWindowAsync(
                conversation.Id,
                windowExpiresAt,
                cancellationToken);
        }

        var handoffCommand = ordered
            .Select(m => m.Text)
            .FirstOrDefault(text => IsHandoffCommand(text));
        if (handoffCommand is not null)
        {
            await _handoffService.RequestHandoffAsync(
                conversation.Id,
                $"user-requested: {handoffCommand}",
                cancellationToken);
            return;
        }

        if (!await _handoffService.IsAutomationEnabledAsync(conversation.Id, cancellationToken))
        {
            return;
        }

        // Inbound media download: messages with media attachments get
        // resolved, downloaded, and stored under an internal reference so the
        // temporary Meta URL never reaches agent context, and the internal
        // lari-media:<guid> key replaces the transport media_id so stored
        // media is referenced instead of orphaned. Best-effort — a failed
        // download keeps the transport media id and never blocks the run.
        for (var i = 0; i < ordered.Count; i++)
        {
            var message = ordered[i];
            if (message.Attachments is { Count: > 0 })
            {
                var resolved = await _mediaDownloader.ResolveAttachmentsAsync(
                    message,
                    conversation.TenantId,
                    cancellationToken);
                if (resolved.Count > 0)
                {
                    ordered[i] = message with { Attachments = resolved };
                }
            }
        }

        var text = BuildAgentInput(ordered);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var result = await RunAgentAsync(conversation, text, cancellationToken);
        await EnqueueResultAsync(conversation, result, first.ExternalMessageId, cancellationToken);
    }

    private async Task NotifyActivityObserversAsync(
        ChannelActivityObservation observation,
        CancellationToken cancellationToken)
    {
        foreach (var observer in _activityObservers)
        {
            await observer.ObserveAsync(observation, cancellationToken);
        }
    }

    private bool IsHandoffCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = text.Trim();
        return _options.HandoffCommands.Any(command =>
            string.Equals(command, normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Builds the agent input for an ordered batch of messages. Text lines are
    /// joined, and each attachment is referenced by its internal
    /// <c>lari-media:&lt;guid&gt;</c> key (already resolved by the media
    /// downloader), which replaces the transport <c>media_id</c> so stored
    /// media is referenced instead of orphaned.
    /// Media-only inbound messages produce no agent run.
    /// </summary>
    private static string BuildAgentInput(IReadOnlyList<InboundChannelMessage> messages)
    {
        if (!messages.Any(m => !string.IsNullOrWhiteSpace(m.Text)))
        {
            return string.Empty;
        }

        return string.Join("\n", messages
            .Select(FormatMessage)
            .Where(line => line.Length > 0));
    }

    private static string FormatMessage(InboundChannelMessage message)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(message.Text))
        {
            lines.Add(message.Text);
        }

        foreach (var attachment in message.Attachments ?? [])
        {
            lines.Add($"[{attachment.Type.ToString().ToLowerInvariant()} {attachment.Id}]");
        }

        return string.Join("\n", lines);
    }

    private async Task<AgentRunResult> RunAgentAsync(
        ChannelConversation conversation,
        string input,
        CancellationToken cancellationToken)
    {
        if (_options.RouterAgentId is not { } routerAgentId)
        {
            throw new InvalidOperationException(
                "WhatsApp worker: Modules:whatsapp:RouterAgentId is not configured.");
        }

        var request = new AgentRunRequest(new AgentId(routerAgentId), input)
        {
            RunId = Guid.CreateVersion7(),
            SessionId = conversation.AgentSessionId?.ToString(),
            TenantId = conversation.TenantId,
            UserId = conversation.ExternalConversationId,
            ExecutionMode = AgentRunExecutionMode.Model
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var timeoutTimer = _options.AgentRunTimeout > TimeSpan.Zero
            ? _clock.CreateTimer(_ => timeoutCts.Cancel(), null, _options.AgentRunTimeout, Timeout.InfiniteTimeSpan)
            : null;

        var output = new StringBuilder();
        var failed = false;
        var toolError = false;
        var approval = false;

        try
        {
            await foreach (var agentEvent in _agentRuntime.RunAsync(request, timeoutCts.Token))
            {
                switch (agentEvent.Type)
                {
                    case AgentRunEventType.OutputDeltaProduced:
                        output.Append(agentEvent.Message);
                        break;
                    case AgentRunEventType.ApprovalRequested:
                        approval = true;
                        break;
                    case AgentRunEventType.RunFailed:
                    case AgentRunEventType.RunCancelled:
                    case AgentRunEventType.ToolAuthorizationDenied:
                    case AgentRunEventType.BudgetExceeded:
                    case AgentRunEventType.ContextLimitExceeded:
                        failed = true;
                        break;
                    case AgentRunEventType.ToolCallCompleted:
                        if (IsToolError(agentEvent))
                        {
                            toolError = true;
                        }

                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AgentRunResult(string.Empty, AgentRunOutcome.TimedOut);
        }

        // never surface partial output as Completed. A timeout cancels the
        // run, but a runtime may end its stream normally instead of throwing;
        // the accumulated output is then partial and must be reported as a
        // timeout so the configured fallback message is sent instead.
        if (timeoutCts.IsCancellationRequested)
        {
            return new AgentRunResult(string.Empty, AgentRunOutcome.TimedOut);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (failed)
        {
            return new AgentRunResult(string.Empty, AgentRunOutcome.Failed);
        }

        if (approval)
        {
            return new AgentRunResult(string.Empty, AgentRunOutcome.RequiresApproval);
        }

        var text = output.ToString().Trim();
        if (text.Length == 0 && toolError)
        {
            return new AgentRunResult(string.Empty, AgentRunOutcome.Failed);
        }

        return new AgentRunResult(text, AgentRunOutcome.Completed);
    }

    private async Task EnqueueResultAsync(
        ChannelConversation conversation,
        AgentRunResult result,
        string replyToExternalMessageId,
        CancellationToken cancellationToken)
    {
        var message = result.Outcome switch
        {
            AgentRunOutcome.TimedOut => _options.AgentTimeoutMessage,
            AgentRunOutcome.Failed => _options.AgentFailureMessage,
            AgentRunOutcome.RequiresApproval => _options.ApprovalRequiredMessage,
            _ => result.Output,
        };

        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        foreach (var chunk in WhatsAppTextSplitter.Split(message))
        {
            await _outbox.EnqueueAsync(
                new ChannelOutboxEnvelope(
                    conversation.TenantId,
                    conversation.Id,
                    ChannelName,
                    conversation.ChannelAccountId,
                    conversation.ExternalConversationId,
                    new OutboundChannelMessage(
                        ChannelName,
                        conversation.ChannelAccountId,
                        conversation.ExternalConversationId,
                        chunk,
                        ReplyToExternalMessageId: replyToExternalMessageId),
                    conversation.CustomerServiceWindowExpiresAt ?? DateTimeOffset.MinValue,
                    ReplyToExternalMessageId: replyToExternalMessageId),
                _clock.GetUtcNow(),
                cancellationToken);
        }
    }

    /// <summary>
    /// Inspects a <c>ToolCallCompleted</c> event's data for an error
    /// indicator. The runtime shapes the data as
    /// <c>{ toolCallId, toolName, error?, isError }</c>; the worker only
    /// reflects on the convention instead of depending on the runtime type.
    /// </summary>
    private static bool IsToolError(AgentRunEvent agentEvent)
    {
        if (agentEvent.Data is not { } data)
        {
            return false;
        }

        var isError = data.GetType().GetProperty("isError")?.GetValue(data);
        if (isError is bool isErrorValue)
        {
            return isErrorValue;
        }

        var error = data.GetType().GetProperty("error")?.GetValue(data);
        return error is string { Length: > 0 };
    }

    private enum AgentRunOutcome
    {
        Completed,
        TimedOut,
        Failed,
        RequiresApproval,
    }

    private sealed record AgentRunResult(string Output, AgentRunOutcome Outcome);

    private sealed record ConversationKey(string TenantId, string ChannelAccountId, string ExternalConversationId)
    {
        public static ConversationKey For(InboundChannelMessage message)
            => new(message.TenantId, message.ChannelAccountId, message.ExternalConversationId);
    }
}
