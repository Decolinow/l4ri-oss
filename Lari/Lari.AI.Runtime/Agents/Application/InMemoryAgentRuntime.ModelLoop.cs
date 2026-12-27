using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Lari.AI.Runtime.Agents.Application;

// The model and tool loop.
public sealed partial class InMemoryAgentRuntime
{
    private async IAsyncEnumerable<AgentRunEvent> RunModelLoopAsync(
        IChatClient chatClient,
        AgentExecutionContext context,
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        string userId,
        bool resumePendingToolCalls,
        ToolCallCheckpoint? resumeCheckpoint,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = context.Agent;
        var request = context.Request;
        var language = await ResolveNoticeLanguageAsync(tenantId, userId, cancellationToken);
        // The counters of the whole delegation tree: a root run creates them, a delegated child shares its root's. A run that
        // resumes after an approval raises them to what the pause recorded, and keeps the brand the host pinned it to.
        var rootBudget = request.RootBudget ?? new RootRunBudget();
        if (resumeCheckpoint?.RootBudget is { } pausedBudget)
        {
            rootBudget.RestoreAtLeast(pausedBudget);
        }

        request = request with
        {
            RootBudget = rootBudget,
            BrandId = request.BrandId ?? resumeCheckpoint?.BrandId,
            ChannelId = request.ChannelId ?? resumeCheckpoint?.ChannelId
        };
        // Resolved here too: a resumed run builds its context with the host's limits.
        context = context with { Request = request, Limits = await ResolveRunLimitsAsync(agent, tenantId, cancellationToken) };
        var messages = new List<Microsoft.Extensions.AI.ChatMessage>();

        Guid? sessionId = null;
        if (!string.IsNullOrEmpty(request.SessionId)
            && Guid.TryParse(request.SessionId, out var pid))
        {
            sessionId = pid;
        }

        var placeholderContext = new PlaceholderResolutionContext
        {
            PermissionCeiling = request.PermissionCeiling,
            RunId = runId,
            AgentId = agent.Id,
            AgentName = agent.Name,
            TenantId = tenantId,
            UserId = userId,
            SessionId = sessionId?.ToString() ?? string.Empty,
            KnowledgeScope = request.BrandId,
            Trust = PlaceholderTrust.OperatorTemplate
        };
        // User input and tool output are not operator-authored: they never expand secrets or configured placeholders.
        var untrustedPlaceholderContext = placeholderContext.WithTrust(PlaceholderTrust.Untrusted);

        var systemPrompt = agent.SystemPrompt;
        var modelMetadata = chatClient.GetService<ChatClientMetadata>();
        // The agent's own model decides the context window; the client only supplies the provider.
        var effectiveMetadata = string.IsNullOrWhiteSpace(agent.ModelId)
            ? modelMetadata
            : new ChatClientMetadata(modelMetadata?.ProviderName, modelMetadata?.ProviderUri, agent.ModelId);
        var contextBudget = await ResolveContextBudgetAsync(chatClient, effectiveMetadata, cancellationToken);
        var estimator = contextBudget.CreateTokenCounter(effectiveMetadata?.ProviderName, effectiveMetadata?.DefaultModelId);
        var exactCounts = chatClient.GetService(typeof(ITokenCounterSource)) as ITokenCounterSource;
        var tokenCounter = new ObservedTokenCounter(
            exactCounts?.CreateCounter(effectiveMetadata?.DefaultModelId, estimator) ?? estimator,
            RecordTokenCountWork,
            exactCounts is not null);
        // Per-run memo: each message is tokenized once instead of re-scanning
        // the whole transcript before every model call.
        // A provider that shortens the context itself leaves the runtime only the hard limit, and its own compactor as the net.
        var serverContext = ServerManagedContext.For(contextBudget, chatClient, effectiveMetadata?.DefaultModelId);
        if (contextBudget.Strategy is CompactionStrategy.ServerCompaction or CompactionStrategy.ClearToolUses)
        {
            contextBudget = contextBudget with
            {
                Strategy = CompactionStrategy.Extractive,
                CompactionTriggerRatio = serverContext is null ? contextBudget.CompactionTriggerRatio : 1d
            };
        }

        var tokenLedger = new MessageTokenLedger(tokenCounter, serverContext);
        var contextCompactor = ResolveContextCompactor(contextBudget);
        var knowledgeBases = await VisibleKnowledgeBasesAsync(agent, tenantId, request.BrandId, cancellationToken);
        if (knowledgeBases.Count > 0)
        {
            var kbList = string.Join(", ", knowledgeBases);
            systemPrompt += $"\n\nAuthorized shared knowledge collections for this specialist: {kbList}. Prefer the collection that best matches the request, and use focused document follow-up when a broad result is not enough." + KnowledgeAnswerInstruction;
        }
        var promptTemplate = systemPrompt;
        systemPrompt = await _placeholderSubstitution.SubstituteAsync(systemPrompt, placeholderContext, cancellationToken);
        var substitutedLength = systemPrompt?.Length ?? 0;

        // Skills the agent has pre-activated are loaded with the prompt, so the model needs no read_skill round for them.
        foreach (var binding in agent.SkillBindings.Where(binding => binding.IsEnabled && binding.PreActivated))
        {
            var (preActivated, _) = await EvaluateSkillAsync(agent, binding.SkillKey, null, tenantId, cancellationToken);
            if (preActivated is not null && !string.IsNullOrWhiteSpace(preActivated.Skill.Instructions))
            {
                systemPrompt += $"\n\nActive skill '{preActivated.Skill.Key}':\n{preActivated.Skill.Instructions}";
            }
        }

        // Models sometimes emit a natural-language preamble such as
        // "I will delegate this" and then stop without producing the actual
        // function call. Make the protocol explicit for every agent that has
        // delegation functions available: the handoff only exists once the
        // delegate_to_* function is emitted and executed.
        // A chat session's earlier skill activations are revalidated and restored here, before the first model request, so the restored
        // tools are in the tool list from the start of the run: no mid-run change and no signed-thinking reset for them. A run that
        // resumes after a pause already did this.
        var skillsChangedAtStart = false;
        if (!resumePendingToolCalls
            && await RestoreConversationSkillsAsync(agent, sessionId?.ToString(), userId, tenantId, cancellationToken) is { } restoredSkills)
        {
            skillsChangedAtStart = true;
            var restoredEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.SkillRestored, restoredSkills.Message, tenantId)
                with { Data = restoredSkills.Data };
            restoredEvent = await PublishEventAsync(restoredEvent, context, cancellationToken);
            yield return restoredEvent;
        }

        var offersUserQuestions = request.AllowsUserQuestions && _userQuestions.Enabled && _runStore.SupportsUserQuestions;
        var functions = await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId?.ToString(), cancellationToken, offersUserQuestions, !request.AllowsUserQuestions, request.BrandId);
        var estimatedToolSchemaTokens = ContextBudgetManager.EstimateToolTokens(
            functions,
            contextBudget.CharactersPerToken);
        var messageInputTokenBudget = Math.Max(
            128,
            contextBudget.InputTokenBudget - estimatedToolSchemaTokens);
        if (functions.OfType<DelegateAIFunction>().Any())
        {
            systemPrompt += """

            Delegation protocol: when a specialist should handle work, emit the matching
            handoff function call immediately. Do not only announce or describe that you
            will delegate; an announcement is not a delegation and must be followed by
            the actual handoff call in the same turn. Only describe a handoff as started
            after the call has been executed. The task argument must be self-contained:
            preserve relevant user-provided names, URLs, constraints, known facts, and
            expected deliverables. A generic placeholder label is not a valid handoff.
            A specialist may have tools you do not have: never answer that an action or
            a tool is unavailable while a specialist could take the request; hand it off.
            """;
        }

        // Automatic recall is off by default, so an agent that can search memory is told to do it before giving up.
        if (functions.Any(function => string.Equals(function.Name, MemorySearchToolName, StringComparison.OrdinalIgnoreCase))
            && await GrantsMemorySearchAsync(agent, tenantId, cancellationToken))
        {
            systemPrompt += "\n\n" + MemorySearchInstruction;
        }

        // The tool was withheld from this user (their access profile cannot run tools): without this the model only says
        // it could not confirm that the fact was saved.
        if (agent.Tools.Any(tool => string.Equals(tool.Name, MemorySaveToolName, StringComparison.OrdinalIgnoreCase))
            && !functions.Any(function => string.Equals(function.Name, MemorySaveToolName, StringComparison.OrdinalIgnoreCase)))
        {
            systemPrompt += "\n\n" + MemorySaveUnavailableInstruction;
        }

        var replyLanguage = await ResolveReplyLanguageAsync(agent, request, tenantId, userId, sessionId, cancellationToken);
        if (replyLanguage is not null)
        {
            systemPrompt += "\n\n" + ReplyLanguageInstruction(replyLanguage);
        }

        DebugLog(
            "Execution loop initialized. RunId={RunId} Agent={AgentName} ResumePendingToolCalls={ResumePendingToolCalls} MessageCount={MessageCount} FunctionCount={FunctionCount} Functions={Functions} Provider={Provider} Model={Model}",
            runId.Value,
            agent.Name,
            resumePendingToolCalls,
            messages.Count,
            functions.Count,
            string.Join(",", functions.Select(function => function.Name)),
            agent.ChatClientName,
            agent.ModelId);

        // A client that can withhold declared tools gets every skill tool up front, so reading a skill changes no tool list.
        var skillToolCatalog = agent.SkillBindings.Count > 0
            && _toolRegistry is not null
            && functions.Any(function => function.Name == SkillTools.ReadSkillToolName)
            && SupportsDeferredTools(chatClient, agent.ModelId)
                ? await ResolveSkillToolCatalogAsync(agent, tenantId, userId, cancellationToken)
                : null;
        var requestTools = functions;

        var durableHistory = sessionId.HasValue && _messageStore != null;
        var midSystem = durableHistory && !request.BatchProcessing && !string.IsNullOrWhiteSpace(systemPrompt)
            && Supports(chatClient, MidSystemServiceKey, agent.ModelId);
        var promptKey = midSystem ? SystemPromptKey(promptTemplate + "\0" + systemPrompt![substitutedLength..]) : string.Empty;
        var currentPrompt = systemPrompt;
        var effortName = agent.ReasoningEffort is { } configured && configured != ReasoningEffort.None ? configured.ToString() : null;
        ConversationSystem? conversationSystem = null;
        // Set when the effort changes by message and the top-level value stays the one the conversation started with.
        string? messageEffort = null;
        var requestEffort = agent.ReasoningEffort;
        // The history was copied from another run: without a correction there is no new message of the person.
        var forked = false;

        // A run paused without durable history continues from the transcript its checkpoint kept when it paused.
        // The stored copy is dropped once it is read, so a second pause stores a fresh one.
        var retainedTranscript = resumePendingToolCalls && !durableHistory
            ? ReadPausedTranscript(resumeCheckpoint?.TranscriptJson)
            : null;
        // What the user sent this turn: as it is stored, and as this run's model gets it.
        var canonicalInput = request.Input;
        var userInput = request.Input;
        // The message before this turn's one: a short follow-up is recalled with it, automatically or when the model asks.
        string? recallPreviousInput = null;
        LargeInputDelivery? inputDelivery = null;
        var continuedTranscript = !resumePendingToolCalls && retainedTranscript is null && request.ContinuesRunId is { } continuedRunId
            ? await ReadContinuedTranscriptAsync(continuedRunId, request, cancellationToken)
            : null;
        if (retainedTranscript is not null)
        {
            messages.AddRange(retainedTranscript);
            await SaveCheckpointAsync(runId, resumeCheckpoint! with { TranscriptJson = null }, CancellationToken.None);
        }
        else if (continuedTranscript is not null)
        {
            // The earlier run's signed reasoning belongs to its own request, so only its text is sent again.
            ThinkingReplay.Reset(continuedTranscript);
            messages.AddRange(continuedTranscript);
            messages.Add(new ChatMessage(ChatRole.User,
                "Follow-up from the agent that delegated this task. Earlier limit notices no longer apply; do not repeat work already done.\n\n" + request.Input));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.System, systemPrompt));
            }

            var attachments = await ResolveAttachmentAccessAsync(
                agent, functions.Select(function => function.Name).ToArray(), contextBudget, messageInputTokenBudget,
                tenantId, userId, cancellationToken);
            if (!resumePendingToolCalls)
            {
                // The input of this turn takes its share of the attachment space first, ahead of older turns.
                canonicalInput = LargeInputNotice.Canonicalize(
                    await _placeholderSubstitution.SubstituteAsync(request.Input, untrustedPlaceholderContext, cancellationToken));
                userInput = await AdaptAttachmentsAsync(
                    canonicalInput, attachments, expiredFileIds: null, tenantId, userId,
                    sessionId?.ToString() ?? request.WorkspaceSessionId, cancellationToken);
                inputDelivery = attachments.Delivery;
            }

            if (durableHistory)
            {
                var history = await LoadHistoryAsync(
                    new HistoryLoadRequest(
                        runId, request, agent, chatClient, contextBudget, contextCompactor, serverContext?.Wrap(tokenCounter) ?? tokenCounter,
                        tenantId, userId, sessionId!.Value, messageInputTokenBudget,
                        tokenCounter.CountTokens(messages) + tokenCounter.CountTokens(userInput),
                        attachments,
                        resumePendingToolCalls ? resumeCheckpoint : null, ServerManaged: serverContext is not null, MidSystem: midSystem),
                    cancellationToken);
                forked = history.Forked;

                if (midSystem && history.System is { } stored)
                {
                    conversationSystem = stored;
                    systemPrompt = stored.Text;
                    messages[0] = new ChatMessage(ChatRole.System, stored.Text);
                    if (effortName is not null && Supports(chatClient, MidEffortServiceKey, agent.ModelId)
                        && Enum.TryParse<ReasoningEffort>(stored.Effort, out var baseEffort))
                    {
                        messageEffort = effortName;
                        requestEffort = baseEffort;
                    }
                    else
                    {
                        history.Messages.RemoveAll(message => message.AdditionalProperties?.ContainsKey(ChatMessageKinds.SystemEffortKey) == true);
                    }
                }
                else if (midSystem)
                {
                    await StoreSystemRecordAsync(ChatMessageKinds.SystemBase, systemPrompt!, ChatMessageKinds.SystemKeyKey, promptKey, effortName,
                        tenantId, sessionId!.Value, runId.Value, cancellationToken);
                }

                requestTools = skillToolCatalog is null ? functions : DeferredToolList(functions, skillToolCatalog, history.Messages);

                // With withheld skill tools a restored skill changes nothing; the fingerprint below covers a dropped one.
                if (skillsChangedAtStart && skillToolCatalog is null)
                {
                    // The tool list of this run differs from the one the stored turns were signed against (skills restored, or dropped), so
                    // the signed reasoning of the history would fail the provider's prefix check. Only the text of the reasoning is kept.
                    ThinkingReplay.Reset(history.Messages);
                }

                ThinkingReplay.ResetSignedElsewhere(history.Messages, ThinkingReplay.Fingerprint(systemPrompt, requestTools));

                messages.AddRange(history.Messages);
                if (history.Compaction is { } compaction)
                {
                    LariDiagnostics.RecordContextCompaction(
                        reactive: false, CompactionStrategyLabel(compaction.Strategy));
                    var compactedEvent = CreateEvent(
                        runId, await seq.NextAsync(), AgentRunEventType.ContextCompacted, history.CompactionMessage!, tenantId)
                        with { Data = compaction };
                    compactedEvent = await PublishEventAsync(compactedEvent, context, cancellationToken);
                    yield return compactedEvent;
                }
            }
        }

        // A run without a session/message store must still be resumable. The
        // durable checkpoint contains the model's exact tool round, so rebuild
        // a synthetic assistant message when history cannot provide it.
        if (resumePendingToolCalls && resumeCheckpoint is { Calls.Count: > 0 })
        {
            var checkpointCallIds = resumeCheckpoint.Calls
                .Select(call => call.CallId)
                .ToHashSet(StringComparer.Ordinal);
            var historyCallIds = messages
                .Where(message => message.Role == ChatRole.Assistant)
                .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
                .Select(call => call.CallId)
                .ToHashSet(StringComparer.Ordinal);
            if (!checkpointCallIds.IsSubsetOf(historyCallIds))
            {
                var assistantMessage = new ChatMessage(ChatRole.Assistant, string.Empty);
                foreach (var call in resumeCheckpoint.Calls)
                {
                    assistantMessage.Contents.Add(ToFunctionCallContent(call));
                }

                messages.Add(assistantMessage);
            }
        }

        // A fork without a correction goes on from the copied history; there is no new message of the person.
        if (!resumePendingToolCalls && continuedTranscript is null && !(forked && string.IsNullOrWhiteSpace(request.Input)))
        {
            // Set when the recalled block goes after the user message, as a recall_memory call and its result.
            ChatMessage? recalledToolBlock = null;

            // The history keeps the canonical form (the file tools' notice and manifest); this run's model was given what its own
            // tools allow, and a later turn with another agent starts from the canonical form again.
            if (_memoryContextInjector is not null)
            {
                var memoryMessage = await _memoryContextInjector.BuildMemoryContextAsync(
                    tenantId,
                    userId,
                    // Memory is looked up with what the person wrote at the start, not with the notice boilerplate.
                    LargeInputNotice.PlainText(canonicalInput),
                    sessionId?.ToString(),
                    agent.Id,
                    cancellationToken,
                    previousUserInput: recallPreviousInput = PreviousUserInput(messages),
                    alreadyPresentMemoryIds: Lari.AI.Runtime.Memory.Application.MemoryContextInjector.PresentMemoryIds(messages));
                memoryMessage = await GuardRecalledAsync(memoryMessage, context, runId, cancellationToken);
                if (memoryMessage is not null && _memoryContextInjector.RecallsAsToolResult)
                {
                    recalledToolBlock = memoryMessage;
                }
                else if (memoryMessage is not null)
                {
                    messages.Add(memoryMessage);

                    // Stored with the turn, before the user message: a provider that signs reasoning against the prefix
                    // (Anthropic) needs the next round and the next turn to resend exactly the block this turn was answered with.
                    if (sessionId.HasValue && _messageStore != null)
                    {
                        await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                        {
                            TenantId = tenantId,
                            Content = memoryMessage.Text,
                            Metadata = RecalledMemoryMetadata(memoryMessage),
                            RunId = runId.Value
                        }, cancellationToken);
                    }
                }
            }

            // The date or time the agent asks for: a message of the turn, not part of the system prompt, stored so that later
            // requests resend the same bytes and the provider's prompt cache keeps matching.
            var timeContext = agent.TimeContext != AgentTimeContext.None ? agent.TimeContext : _contextOptions.DefaultTimeContext;
            if (timeContext != AgentTimeContext.None)
            {
                var timeBlock = await TimeContextBlockAsync(timeContext, tenantId, cancellationToken);
                messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, timeBlock));
                if (sessionId.HasValue && _messageStore != null)
                {
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = timeBlock,
                        Metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.TimeContext },
                        RunId = runId.Value
                    }, cancellationToken);
                }
            }

            // What the host modules know for certain right now, so the answer does not rest on what was said before.
            foreach (var provider in _turnFactsProviders)
            {
                var facts = await TurnFactsBlockAsync(provider, tenantId, userId, cancellationToken);
                if (facts is null)
                {
                    continue;
                }

                messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, facts));
                if (sessionId.HasValue && _messageStore != null)
                {
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = facts,
                        Metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.TurnFacts },
                        RunId = runId.Value
                    }, cancellationToken);
                }
            }

            // The media the user attached, as references only (the content is not included). It is stored with the turn, before the
            // user message, so every later round and turn resends the same text; the person's own history hides it.
            var mediaBlock = MediaReferenceBlock.Format(request.MediaReferences);
            if (mediaBlock.Length > 0)
            {
                var mediaMetadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.MediaContext };
                var mediaMessage = new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, mediaBlock);
                var imageIds = string.Join(',', request.MediaReferences
                    .Where(reference => reference.Kind == MediaReference.ImageKind)
                    .Select(reference => reference.MediaId));
                if (imageIds.Length > 0)
                {
                    mediaMetadata[ChatMessageKinds.MediaImageIdsKey] = imageIds;
                    mediaMessage.AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        [ChatMessageKinds.MediaImageIdsKey] = imageIds
                    };
                }

                messages.Add(mediaMessage);
                if (sessionId.HasValue && _messageStore != null)
                {
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = mediaBlock,
                        Metadata = mediaMetadata,
                        RunId = runId.Value
                    }, cancellationToken);
                }
            }

            // A spoken message is answered by ear. A message of the turn, not part of the system prompt, so the stable cache block stays
            // the same as for typed text. A delegated child answers its parent, not the person.
            if (request.InputOrigin.IsVoice() && request.DelegationDepth == 0)
            {
                messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, SpokenReplyInstruction));
                if (sessionId.HasValue && _messageStore != null)
                {
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = SpokenReplyInstruction,
                        Metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.SpokenReply },
                        RunId = runId.Value
                    }, cancellationToken);
                }
            }

            // What the host adds for the model alone, kept so a later turn resends the same prefix.
            if (request.ModelContext is { Length: > 0 } modelContext)
            {
                messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, modelContext));
                if (sessionId.HasValue && _messageStore != null)
                {
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = modelContext,
                        Metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RequestContext },
                        RunId = runId.Value
                    }, cancellationToken);
                }
            }

            messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, userInput));

            // Save User Message
            if (sessionId.HasValue && _messageStore != null)
            {
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    Content = canonicalInput,
                    Metadata = WithVoiceMetadata(UserInputMetadata(userInput, request.MediaReferences, inputDelivery), request),
                    RunId = runId.Value
                }, cancellationToken);
            }

            if (conversationSystem is not null)
            {
                await AddSystemUpdatesAsync(
                    messages, conversationSystem, currentPrompt!, promptKey, messageEffort, tenantId, sessionId!.Value, runId.Value, cancellationToken);
            }

            if (recalledToolBlock is not null)
            {
                await AddRecallToolRoundAsync(messages, recalledToolBlock, tenantId, sessionId, runId, cancellationToken);
            }
        }

        var describedImages = await AttachImagesAsync(
            messages, chatClient, effectiveMetadata, tenantId, userId, agent.ChatClientName, agent.ModelId,
            functions.Any(function => string.Equals(function.Name, Lari.AI.Runtime.Tools.BuiltIn.ImageTools.AnalyzeImageToolName, StringComparison.Ordinal)),
            new ModelCallAttribution(
                tenantId, userId, sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(), runId.Value.ToString(), agent.Id.Value.ToString(), "vision",
                RootRunId: request.RootRunId?.Value.ToString(), AgentName: agent.Name, BrandId: request.BrandId),
            cancellationToken);
        foreach (var described in describedImages)
        {
            // The automatic description is a model call the run paid for: it counts toward the cost ceiling like the turns do.
            if (described.CostUsd is { } describedCost)
            {
                rootBudget.AddCost(describedCost);
            }

            // One event per vision call the run paid for. The description is image content and stays out of it.
            var tokens = described.Usage ?? new TokenUsage(0, 0);
            var visionMessage = $"Image {described.MediaId} described automatically | Vision: {described.Provider}/{described.ModelId}"
                + (described.Usage is null ? " | Usage not reported" : $" | Input: {tokens.InputTokens} | Output: {tokens.OutputTokens}")
                + (described.CostUsd is { } visionCost ? $" | Est. Cost: {visionCost:F6} USD" : string.Empty)
                + (described.DurationMs is { } duration ? $" | {duration} ms" : string.Empty);
            var visionEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UsageRecorded, visionMessage, tenantId) with
            {
                Data = new LariUsageRecorded(tokens, described.CostUsd, "USD")
            };
            visionEvent = await PublishEventAsync(visionEvent, context, CancellationToken.None);
            yield return visionEvent;
        }

        // Compaction is only needed when the transcript exceeds the budget.
        // Under budget every compactor returns the same messages, so skipping
        // the call changes nothing the model receives.
        var tokensToFit = exactCounts is null
            ? tokenLedger.CountTokens(messages)
            : await tokenCounter.CountTokensAsync(messages, cancellationToken);
        if (tokensToFit > Math.Max(128, messageInputTokenBudget))
        {
            var tokensBeforeInitialCompaction = tokenLedger.CountTokens(messages);
            var messageCountBeforeInitialCompaction = messages.Count;
            messages = (await contextCompactor.CompactAsync(
                messages,
                messageInputTokenBudget,
                contextBudget,
                tokenCounter,
                tenantId,
                cancellationToken)).ToList();
            if (tokenLedger.CountTokens(messages) < tokensBeforeInitialCompaction)
            {
                // A history that compacted once compacts again; its signed thinking blocks are bound to the old prefix.
                ThinkingReplay.Reset(messages);
                LariDiagnostics.RecordContextCompaction(reactive: false, CompactionStrategyLabel(contextBudget.Strategy));
                var tokensAfterInitialCompaction = tokenLedger.CountTokens(messages);
                var initialEvent = CreateEvent(
                    runId,
                    await seq.NextAsync(),
                    AgentRunEventType.ContextCompacted,
                    $"Content was left out to fit the context window: {tokensBeforeInitialCompaction} -> {tokensAfterInitialCompaction} tokens.",
                    tenantId)
                    with
                {
                    Data = new ContextCompactionRecorded(
                        tokensBeforeInitialCompaction,
                        tokensAfterInitialCompaction,
                        DroppedMessageCount: Math.Max(0, messageCountBeforeInitialCompaction - messages.Count),
                        contextBudget.Strategy,
                        Reactive: false)
                };
                initialEvent = await PublishEventAsync(initialEvent, context, cancellationToken);
                yield return initialEvent;
            }
        }

        var chatOptions = new ChatOptions
        {
            ModelId = string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId,
            Temperature = request.TemperatureOverride ?? agent.Temperature,
            TopP = agent.TopP,
            TopK = agent.TopK,
            // The agent's own limit is the operator's cap; an agent without one sends none, so the provider allows the longest answer
            // the model gives (and the Anthropic adapter sends the model's maximum, which its API requires).
            MaxOutputTokens = agent.MaxOutputTokens is > 0 ? agent.MaxOutputTokens : null,
            Tools = functions.Count > 0 ? functions.Cast<AITool>().ToList() : null,
            // null (the default) sends no Reasoning block, preserving today's
            // request shape/cost for agents that don't opt in.
            Reasoning = requestEffort is null && agent.ReasoningOutput is null
                ? null
                : new ReasoningOptions { Effort = requestEffort, Output = agent.ReasoningOutput }
        };

        serverContext?.Apply(chatOptions);
        if (agent.AllowCodeExecution)
        {
            (chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary())[CodeExecutionConventions.OptionKey] = true;
        }

        if (request.BatchProcessing)
        {
            (chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary())[PricingServiceTiers.BatchCallKey] = true;
        }

        // A response schema is the only thing that adds a response format; an agent without one sends exactly what it
        // sent before. The strictness flag travels as an option because the abstraction has no member for it.
        JsonNode? responseSchemaNode = null;
        // An agent that answers software with JSON can ask to answer a person in a conversation in plain text instead.
        var inConversation = !string.IsNullOrEmpty(request.SessionId)
            && agent.Tags.Contains(AgentDefinitions.SchemaOutsideConversationsTag, StringComparer.Ordinal);
        if (agent.ResponseSchema is { } responseSchema && !inConversation)
        {
            var schemaProblem = responseSchema.Validate();
            if (schemaProblem is not null)
            {
                var invalidSchema = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    $"Agent '{agent.Name}' has an unusable response schema: {schemaProblem}",
                    "response_schema_invalid",
                    data: new { reason = "response_schema_invalid", code = "response_schema_invalid" });
                if (invalidSchema is not null)
                {
                    yield return invalidSchema;
                }

                yield break;
            }

            responseSchemaNode = JsonNode.Parse(responseSchema.SchemaJson);
            chatOptions.ResponseFormat = ChatResponseFormat.ForJsonSchema(
                JsonSerializer.Deserialize<JsonElement>(responseSchema.SchemaJson),
                responseSchema.Name);
            (chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary())[StructuredOutputErrors.StrictOptionKey] = responseSchema.Strict;
        }

        // Run-wide loop budgets. A resumed run continues the counts it had when it paused, so
        // MaxIterations, MaxToolCalls and MaxChildAgents hold across approval rounds.
        var loopCount = resumeCheckpoint?.IterationCount ?? 0;
        var totalToolCalls = resumeCheckpoint?.ToolCallCount ?? 0;
        var totalDelegations = resumeCheckpoint?.DelegationCount ?? 0;
        var skipModelCall = resumePendingToolCalls;
        // Task budget (FN-03): what the model has generated and read from tools in this run, and the part of it that a
        // compaction removed from the history, which the provider can no longer see and so is told.
        var taskTokensSpent = resumeCheckpoint?.TaskTokensSpent ?? 0L;
        var taskTokensRemoved = resumeCheckpoint?.TaskTokensRemoved ?? 0L;
        if (agent.TaskBudgetTokens is { } taskBudget)
        {
            (chatOptions.AdditionalProperties ??= new AdditionalPropertiesDictionary())[ChatRequestOptions.TaskBudgetTokens] = taskBudget;
            ReportRemovedSpend();
        }

        // The assistant and tool messages of the current turn: what a compaction takes from them was spent from the budget.
        long CurrentTurnTokens(List<ChatMessage> history)
            => tokenLedger.CountTokens(history
                .Skip(history.FindLastIndex(message => message.Role == ChatRole.User) + 1)
                .Where(message => message.Role == ChatRole.Assistant || message.Role == ChatRole.Tool)
                .ToList());

        void ReportRemovedSpend()
        {
            if (agent.TaskBudgetTokens is { } total && taskTokensRemoved > 0)
            {
                chatOptions.AdditionalProperties![ChatRequestOptions.TaskBudgetRemaining] = Math.Max(0, total - taskTokensRemoved);
            }
        }

        var delegateFunctionsByName = functions
            .OfType<DelegateAIFunction>()
            .ToDictionary(function => function.Name, StringComparer.Ordinal);
        // Bounds compaction retries across the whole run (not per
        // iteration): a provider that keeps rejecting the prompt must not
        // be retried indefinitely.
        var compactionRetries = 0;

        // The text of the model's last response (the one that asked for no tool): the final response of the run.
        var finalOutput = "";
        // Checked output is held until each model answer was checked whole: text that was streamed cannot be taken back.
        var outputPolicy = _guardrails is null ? null : await _guardrails.GetPolicyAsync(tenantId, agent.Id.Value.ToString(), cancellationToken);
        var holdOutput = outputPolicy is { Mode: not Lari.AI.Core.Guardrails.Domain.GuardrailMode.Off };
        string[] withheldOutput = [];
        // Why the model stopped answering in the latest model call; null when it reported nothing.
        string? finishReason = null;

        // Limits. The iteration and tool-call counts are per run (one agent turn): the agent's own value when it sets one,
        // else the runtime's. The root counters in rootBudget are shared by the whole delegation tree.
        var maxIterations = agent.MaxIterations ?? _runtimeLimits.MaxIterations;
        var maxToolCalls = context.Limits.MaxToolCalls;
        // When a limit is reached the run does not end at once: it makes one closing model call without tools, so the user
        // gets a summary of what was done instead of an empty reply, and then it ends as failed with the reason below.
        string? limitReason = null;
        string? limitMessage = null;
        object? limitValue = null;
        var closing = false;
        var successfulCalls = new Dictionary<string, int>(StringComparer.Ordinal);
        // Calls by tool name, for the agent's per-tool limits; kept across approval rounds like the other counts.
        var callsByTool = new Dictionary<string, int>(
            resumeCheckpoint?.CallsByTool ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase);
        var retrievedSources = new List<RetrievedCitation>();
        var resumed = resumePendingToolCalls || resumeCheckpoint is not null;
        var dataChangingCalls = new List<string>();
        var repeatedCalls = new RepeatedToolCallTracker();
        // Set when a reviewer rejected a tool call of a delegated run (or of its descendant): the work stops at the end of the
        // round with this message, which a delegated run hands to its parent and the root run ends with.
        string? haltAfterRound = null;

        bool TripLimit(string reason, string message, object value)
        {
            limitReason ??= reason;
            limitMessage ??= message;
            limitValue ??= value;
            return true;
        }

        // The limits that do not depend on one call: the cost ceiling and the tree-wide iteration count.
        bool CheckTreeLimits()
        {
            if (limitReason is not null)
            {
                return true;
            }

            if (context.Limits.MaxRunCostUsd is { } ceiling && rootBudget.CostUsd >= ceiling)
            {
                return TripLimit("cost_limit", LimitNotice(language, RuntimeNoticeCodes.CostLimit, $"Run stopped: cost limit ({ceiling.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)} USD) reached.", ceiling), ceiling);
            }

            if (_runtimeLimits.MaxRootIterations is { } rootIterations && rootBudget.Iterations >= rootIterations)
            {
                return TripLimit("root_iteration_limit", LimitNotice(language, RuntimeNoticeCodes.RootIterationLimit, $"Run stopped: iteration limit of the whole run ({rootIterations}) reached.", rootIterations), rootIterations);
            }

            return false;
        }

        // Before a tool call: the per-run and the tree-wide tool-call counts, then the tree limits above.
        bool CheckToolCallLimits()
        {
            if (limitReason is not null)
            {
                return true;
            }

            if (totalToolCalls >= maxToolCalls)
            {
                return TripLimit("tool_call_limit", LimitNotice(language, RuntimeNoticeCodes.ToolCallLimit, $"Run stopped: tool call limit ({maxToolCalls}) reached.", maxToolCalls), maxToolCalls);
            }

            if (_runtimeLimits.MaxRootToolCalls is { } rootToolCalls && rootBudget.ToolCalls >= rootToolCalls)
            {
                return TripLimit("root_tool_call_limit", LimitNotice(language, RuntimeNoticeCodes.RootToolCallLimit, $"Run stopped: tool call limit of the whole run ({rootToolCalls}) reached.", rootToolCalls), rootToolCalls);
            }

            return CheckTreeLimits();
        }

        // Advisor consultations (see AgentRunRequest.AdvisorMaxUses): the cap is for the whole run, the provider counts it per turn.
        var advisorGrant = string.IsNullOrWhiteSpace(request.AdvisorModel) ? 0 : request.AdvisorMaxUses ?? ChatRequestOptions.AdvisorDefaultMaxUses;
        var advisorUsed = resumeCheckpoint?.AdvisorUses ?? 0;
        var advisorUsedBeforeTurn = resumeCheckpoint?.AdvisorUsesBeforeTurn ?? 0;
        int? advisorDeclared = null;

        // What the next call may spend on the advisor: the consultations left and the price and size of one. The provider counts the
        // earlier consultations of the same turn against the declared cap, so the cap only takes off those of earlier turns.
        async ValueTask<(int Uses, decimal UseCost, string? Currency, long UseTokens)> PlanAdvisorAsync()
        {
            if (advisorGrant <= 0) return default;
            var promptTokens = (long)tokenLedger.CountTokens(messages) + estimatedToolSchemaTokens;
            var declared = closing ? 0 : Math.Max(0, advisorGrant - advisorUsedBeforeTurn);
            var usedInTurn = advisorUsed - advisorUsedBeforeTurn;
            var useCost = 0m;
            string? currency = null;
            if (_pricingService is not null && declared > 0)
            {
                var price = await _pricingService.GetPricingAsync(modelMetadata?.ProviderName ?? agent.ChatClientName, request.AdvisorModel!, cancellationToken);
                if (price is null || !string.Equals(price.Currency, "USD", StringComparison.OrdinalIgnoreCase))
                {
                    // Money that cannot be counted cannot be limited.
                    declared = 0;
                }
                else
                {
                    currency = price.Currency;
                    useCost = (promptTokens * price.PricePer1MInput + ChatRequestOptions.AdvisorMaxOutputTokens * price.PricePer1MOutput) / 1_000_000m;
                    if (context.Limits.MaxRunCostUsd is { } ceiling && useCost > 0)
                    {
                        var affordable = (int)Math.Clamp(Math.Floor((ceiling - rootBudget.CostUsd) / useCost), 0m, 100m);
                        declared = Math.Min(declared, usedInTurn + affordable);
                    }
                }
            }

            return (Math.Max(0, declared - usedInTurn), useCost, currency, promptTokens + ChatRequestOptions.AdvisorMaxOutputTokens);
        }

        // Declares on the request a cap that lets the next call make `uses` more consultations, no more than the budgets hold.
        void DeclareAdvisor(ChatOptions options, int uses)
        {
            if (advisorGrant <= 0) return;
            var usedInTurn = advisorUsed - advisorUsedBeforeTurn;
            var declared = closing ? 0 : Math.Min(Math.Max(0, advisorGrant - advisorUsedBeforeTurn), usedInTurn + uses);

            // A changed declaration edits the tools, which invalidates the thinking blocks signed before it.
            if (advisorDeclared is { } before ? before != declared : request.ContinuesRunId is not null) ThinkingReplay.Reset(messages);
            advisorDeclared = declared;
            var properties = options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            if (declared > 0)
            {
                properties[ChatRequestOptions.AdvisorModel] = request.AdvisorModel;
                properties[ChatRequestOptions.AdvisorMaxUses] = declared;
            }
            else
            {
                properties.Remove(ChatRequestOptions.AdvisorModel);
                properties.Remove(ChatRequestOptions.AdvisorMaxUses);
            }
        }

        var outcomeLoop = new OutcomeLoop();
        while (closing || loopCount < maxIterations)
        {
            if (cancellationToken.IsCancellationRequested) break;

            var isResumingCheckpointedRound =
                skipModelCall && resumeCheckpoint is not null;

            var toolCalls = new List<FunctionCallContent>();
            var fullContentBuilder = new System.Text.StringBuilder();
            string fullContent = "";
            string reasoningText = "";
            var reasoningProtectedData = new List<string>();
            string? compactionBlock = null;
            string? turnReplay = null;
            UsageDetails? usage = null;
            string? responseModelId = null;
            string? resolvedServiceTier = null;
            finishReason = null;

            if (!skipModelCall)
            {
                // The start of a run already asked; every later call and every resume asks again, so a ceiling reached meanwhile stops it.
                if (_runSpendGate is not null && !string.IsNullOrEmpty(tenantId) && !string.IsNullOrWhiteSpace(request.BrandId)
                    && (loopCount > 0 || resumeCheckpoint is not null)
                    && await _runSpendGate.RefusalAsync(tenantId, request.BrandId, cancellationToken) is { } brandRefusal)
                {
                    LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
                    var brandExceeded = await FinishAsync(
                        runId, tenantId, AgentRunState.Failed, AgentRunEventType.BudgetExceeded, brandRefusal, brandRefusal);
                    if (brandExceeded is not null)
                    {
                        yield return brandExceeded;
                    }

                    yield break;
                }

                DebugLog(
                    "Model request starting. RunId={RunId} Agent={AgentName} Iteration={Iteration} MessageCount={MessageCount} FunctionCount={FunctionCount} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                    runId.Value,
                    agent.Name,
                    loopCount + 1,
                    messages.Count,
                    functions.Count,
                    totalToolCalls,
                    totalDelegations);

                // Proactive trigger: target CompactionTriggerRatio of the
                // budget, not the hard cap, so a summarizing compactor has
                // room to work with rather than being forced into a
                // last-message-only truncation right at the edge.
                var tokensBeforeProactive = tokenLedger.CountTokens(messages);
                var messageCountBeforeProactive = messages.Count;
                var proactiveTrigger = Math.Max(
                    128,
                    (int)(messageInputTokenBudget * contextBudget.CompactionTriggerRatio));
                // A pass that fires compacts to the lower target (hysteresis), so the next rounds append without
                // compacting again and the request prefix changes once, not on every round.
                var proactiveTarget = Math.Max(
                    128,
                    (int)(messageInputTokenBudget * contextBudget.CompactionTargetRatio));
                var tokensAfterProactive = tokensBeforeProactive;
                // Compact only when the transcript is over the proactive target.
                // Under it, the compactor would return the same messages, so the
                // call (and its full-transcript scan) is skipped.
                if (tokensBeforeProactive > proactiveTrigger)
                {
                    var turnTokensBefore = CurrentTurnTokens(messages);
                    // A summarising compactor makes a model call; it is billed to this run's user, session and agent.
                    using (ModelCallUsageScope.Begin(new ModelCallAttribution(
                        tenantId, userId, sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(), runId.Value.ToString(), agent.Id.Value.ToString(), "context",
                        RootRunId: request.RootRunId?.Value.ToString(), AgentName: agent.Name, BrandId: request.BrandId)))
                    {
                        messages = (await contextCompactor.CompactAsync(
                            messages,
                            proactiveTarget,
                            contextBudget,
                            tokenCounter,
                            tenantId,
                            cancellationToken)).ToList();
                    }
                    tokensAfterProactive = tokenLedger.CountTokens(messages);
                    taskTokensRemoved += Math.Max(0, turnTokensBefore - CurrentTurnTokens(messages));
                    ReportRemovedSpend();
                    // The rewrite changed the prefix every signed thinking block was bound to.
                    ThinkingReplay.Reset(messages);
                    LariDiagnostics.RecordContextCompaction(reactive: false, CompactionStrategyLabel(contextBudget.Strategy));
                }

                if (tokensAfterProactive < tokensBeforeProactive)
                {
                    var proactiveEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ContextCompacted,
                        $"Context compacted proactively: {tokensBeforeProactive} -> {tokensAfterProactive} tokens.",
                        tenantId)
                        with
                    {
                        Data = new ContextCompactionRecorded(
                            tokensBeforeProactive,
                            tokensAfterProactive,
                            DroppedMessageCount: Math.Max(0, messageCountBeforeProactive - messages.Count),
                            contextBudget.Strategy,
                            Reactive: false)
                    };
                    proactiveEvent = await PublishEventAsync(proactiveEvent, context, cancellationToken);
                    yield return proactiveEvent;
                }

                // A new turn, or a compaction that may have taken consultations out of the history, starts the provider's count over.
                if (messages.Count > 0 && messages[^1].Role == ChatRole.User || tokensAfterProactive < tokensBeforeProactive)
                {
                    advisorUsedBeforeTurn = advisorUsed;
                }

                var advisor = await PlanAdvisorAsync();
                var advisorHeld = advisor.Uses;

                // A provider can still reject the prompt even after
                // proactive compaction (the token counter is an estimate;
                // the provider also charges for tool schemas and its own
                // formatting overhead). Enumerate manually — rather than
                // `await foreach` — because a `yield return` cannot appear
                // inside a try block that has a catch clause, and retrying
                // requires catching the provider's exception around
                // MoveNextAsync without wrapping the deltas' yield return.
                // Holds the input tokens this call is about to send before the call is made, so parallel calls cannot
                // together exceed a token budget. Output tokens are only known after the call and are committed
                // by the usage store as before. The hold is released on every path that leaves the call, in the finally below.
                BudgetReservation? budgetHold = null;
                GenerationBudgetReservation? costHold = null;
                LariException? holdBreach = null;
                if (_budgetService is not null && !string.IsNullOrEmpty(tenantId))
                {
                    try
                    {
                        // An unpriced model under a cost budget would count as free: with the Block policy the call is
                        // refused before it is sent. Without a cost budget nothing is blocked.
                        if (_billingOptions.UnpricedModelPolicy == UnpricedModelPolicy.Block
                            && _pricingService is not null
                            && (await _budgetService.GetStatusesAsync(tenantId, cancellationToken))
                                .Any(status => status.Budget.LimitType == BudgetLimitType.Currency))
                        {
                            var blockProvider = modelMetadata?.ProviderName ?? "unknown";
                            var blockModel = (string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId)
                                ?? modelMetadata?.DefaultModelId
                                ?? "unknown";
                            if (await _pricingService.GetPricingAsync(blockProvider, blockModel, cancellationToken) is null)
                            {
                                throw new LariException(
                                    LariErrorCategory.BudgetExceeded,
                                    $"Model {blockModel} has no price and a cost budget applies; add a price (Modules:{blockProvider}:Pricing:{blockModel}) or set Lari:Billing:UnpricedModelPolicy to Warn.");
                            }
                        }

                        // A conversation that is already over its per-conversation limit pays for no further call:
                        // only usage that is already recorded can refuse it.
                        if (sessionId.HasValue && _sessionStore is not null
                            && await _sessionStore.GetAsync(sessionId.Value, tenantId, cancellationToken) is { } cachedBeforeCall)
                        {
                            await _budgetService.ValidateConversationUsageAsync(
                                tenantId,
                                string.IsNullOrEmpty(userId) ? null : userId,
                                agent.Id.Value.ToString(),
                                await SessionProcessedTokensAsync(cachedBeforeCall) + cachedBeforeCall.EmbeddingTokens,
                                cancellationToken);
                        }

                        // The advisor gets what the budgets can still hold, down to none: it never refuses a call that fits without it.
                        for (var uses = advisor.Uses; ; uses--)
                        {
                            try
                            {
                                budgetHold = await _budgetService.ReserveTokensAsync(
                                    tenantId,
                                    string.IsNullOrEmpty(userId) ? null : userId,
                                    agent.Id.Value.ToString(),
                                    // What the call can cost, not only what it sends: the messages, the tool schemas the provider counts against
                                    // the same window, and the output the agent may produce (its cap, 0 when it has none). The budget stays exact
                                    // because the committed usage is the actual one; the pre-flight estimate of the admin screen uses the same parts.
                                    (int)Math.Min(int.MaxValue,
                                        tokenLedger.CountTokens(messages) + estimatedToolSchemaTokens
                                            + ResolveHoldOutputTokens(agent.MaxOutputTokens, contextBudget.ReservedOutputTokens)
                                            + uses * advisor.UseTokens),
                                    cancellationToken);

                                costHold = await ReserveModelCallCostAsync(
                                    agent, tenantId, userId, modelMetadata,
                                    tokenLedger.CountTokens(messages) + estimatedToolSchemaTokens,
                                    ResolveHoldOutputTokens(agent.MaxOutputTokens, contextBudget.ReservedOutputTokens),
                                    uses * advisor.UseCost, advisor.Currency,
                                    cancellationToken);
                                advisorHeld = uses;
                                break;
                            }
                            catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded && uses > 0)
                            {
                                if (budgetHold is not null)
                                {
                                    await _budgetService.ReleaseReservationAsync(budgetHold, CancellationToken.None);
                                    budgetHold = null;
                                }
                            }
                        }
                    }
                    catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                    {
                        holdBreach = ex;
                    }
                }

                if (holdBreach is not null)
                {
                    // The token hold may already be taken when the cost check refuses the call; nothing was sent.
                    if (budgetHold is not null)
                    {
                        await _budgetService!.ReleaseReservationAsync(budgetHold, CancellationToken.None);
                    }

                    // Same outcome as a breach of the per-conversation limit: the run ends before the call is made.
                    var holdExceeded = await FinishAsync(
                        runId, tenantId, AgentRunState.Failed, AgentRunEventType.BudgetExceeded, holdBreach.Message, holdBreach.Message);
                    if (holdExceeded is not null)
                    {
                        yield return holdExceeded;
                    }

                    yield break;
                }

                DeclareAdvisor(chatOptions, advisorHeld);

                // One release on every path that leaves the call. The hold stays until the usage is on the ledger,
                // so a parallel call never sees a budget that is spent but neither held nor recorded. A row that only reached the
                // outbox cannot be read by a budget check yet, so its hold is kept until it lapses.
                var budgetReleaseMode = BudgetReleaseMode.Committed;
                try
                {
                    Exception? contextLimitException = null;
                    // What to tell the person when nothing is left to shorten.
                    string? contextLimitDetail = null;
                    // A stream that fails after the provider reported usage still has to bill that usage; the failure is
                    // rethrown once the usage is on the ledger.
                    ExceptionDispatchInfo? streamFailure = null;
                    var usagePartial = false;
                    var usageEstimated = false;
                    using var modelCall = _modelTelemetry.StartCall(
                        System.Diagnostics.Activity.Current, // the run span: WithCurrentActivity makes it current for each step of this loop
                        modelMetadata?.ProviderName ?? agent.ChatClientName,
                        string.IsNullOrWhiteSpace(agent.ModelId) ? modelMetadata?.DefaultModelId : agent.ModelId,
                        agent.Name,
                        tenantId,
                        streaming: true,
                        input: _modelTelemetry.Options.CaptureContent ? messages : null,
                        sessionId: LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId));
                    // One linked source per model call: it fires when the provider stays silent for the idle timeout
                    // (armed before each read, disarmed once the chunk arrived) and never when the caller cancels.
                    using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var idleTimeout = _runtimeLimits.ModelStreamIdleTimeout;
                    var streamToken = idleCancellation.Token;
                    // Reserve models are off unless the agent lists some. A reserve client that cannot be built is skipped
                    // (the run then fails with the main model's error, never with a configuration error of the reserve).
                    var fallbackClients = await ResolveFallbackClientsAsync(agent, tenantId, runId, cancellationToken);
                    var fallbackIndex = 0;
                    var sameModelRetries = 0;
                    IChatClient callClient = new ProviderToolNameChatClient(chatClient);
                    // Rebuilt before every call: a compaction can remove the result that offered a withheld tool.
                    if (skillToolCatalog is not null)
                    {
                        requestTools = DeferredToolList(functions, skillToolCatalog, messages);
                        chatOptions.Tools = requestTools.Cast<AITool>().ToList();
                    }
                    else
                    {
                        requestTools = functions;
                    }

                    var callOptions = chatOptions;
                    string? servedProviderName = null;
                    string? servedModelId = null;
                    var enumerator = callClient
                        .GetStreamingResponseAsync(messages, callOptions, streamToken)
                        .GetAsyncEnumerator(streamToken);
                    // Text held back by OutputDeltaCoalesceInterval, and when the oldest of it arrived.
                    var coalesceInterval = _runtimeLimits.OutputDeltaCoalesceInterval;
                    var pendingDelta = new System.Text.StringBuilder();
                    var pendingDeltaSince = 0L;
                    var firstDeltaPublished = false;
                    try
                    {
                        while (true)
                        {
                            var hasNext = false;
                            AgentRunEvent? reactiveCompactionEvent = null;
                            var reserveSwitched = false;
                            try
                            {
                                if (idleTimeout > TimeSpan.Zero)
                                {
                                    idleCancellation.CancelAfter(idleTimeout);
                                }

                                try
                                {
                                    hasNext = await enumerator.MoveNextAsync();
                                    // A refusal before any text or tool call: a reserve model may still answer.
                                    if (hasNext && fallbackIndex < fallbackClients.Count && fullContentBuilder.Length == 0 && toolCalls.Count == 0
                                        && _runtimeLimits.FallbackOnRefusal
                                        && string.IsNullOrEmpty(enumerator.Current.Text) && ProviderFallbackPolicy.IsRefusal(enumerator.Current))
                                    {
                                        throw new ModelRefusedException();
                                    }
                                }
                                catch (OperationCanceledException) when (
                                    idleCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                                {
                                    throw new TimeoutException(
                                        $"The model did not answer for {idleTimeout.TotalSeconds:0.###} seconds.");
                                }
                                finally
                                {
                                    if (idleTimeout > TimeSpan.Zero)
                                    {
                                        idleCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                                    }
                                }
                            }
                            catch (Exception ex) when (
                                fullContentBuilder.Length == 0
                                && toolCalls.Count == 0
                                && !cancellationToken.IsCancellationRequested
                                && sameModelRetries < context.Limits.ModelCallRetries
                                && ProviderFallbackPolicy.IsProviderUnavailable(ex)
                                && ModelCallRetryPolicy.IsWorthWaitingFor(ex))
                            {
                                // The common retry policy: nothing of this attempt reached the caller and the provider could not serve the call
                                // now, so the same request is sent again after a doubling wait, before any reserve model is tried.
                                sameModelRetries++;
                                var retryDelay = ModelCallRetryPolicy.DelayBefore(
                                    sameModelRetries, _runtimeLimits.ModelCallRetryDelay, ModelCallRetryPolicy.RetryAfterOf(ex), Random.Shared.NextDouble());
                                _logger?.LogWarning(
                                    "Model call failed; repeating it on the same model. RunId={RunId} Agent={AgentName} Model={Model} Repeat={Repeat}/{MaxRepeats} DelayMs={DelayMs} ExceptionType={ExceptionType}",
                                    runId.Value, agent.Name, servedModelId ?? agent.ModelId, sameModelRetries,
                                    context.Limits.ModelCallRetries, (long)retryDelay.TotalMilliseconds, ex.GetType().Name);
                                responseModelId = null;
                                resolvedServiceTier = null;
                                modelCall.RecordRetry();
                                if (retryDelay > TimeSpan.Zero)
                                {
                                    try
                                    {
                                        await Task.Delay(retryDelay, cancellationToken);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        // The run was cancelled while waiting: the next read reports it.
                                    }
                                }

                                await enumerator.DisposeAsync();
                                enumerator = callClient
                                    .GetStreamingResponseAsync(messages, callOptions, streamToken)
                                    .GetAsyncEnumerator(streamToken);
                                reserveSwitched = true;
                            }
                            catch (Exception ex) when (
                                fullContentBuilder.Length == 0
                                && toolCalls.Count == 0
                                && !cancellationToken.IsCancellationRequested
                                && fallbackIndex < fallbackClients.Count
                                && (ex is ModelRefusedException || ProviderFallbackPolicy.IsProviderUnavailable(ex)))
                            {
                                // Nothing of this attempt reached the caller, and the provider is unavailable, at its limit or refused:
                                // the next reserve model answers the same request. A signed reasoning block is bound to the
                                // model that produced it, so none is sent to the reserve model.
                                var reserve = fallbackClients[fallbackIndex++];
                                var reasoningCleared = ThinkingReplay.Reset(messages);
                                reasoningText = string.Empty;
                                reasoningProtectedData.Clear();
                                _logger?.LogWarning(
                                    "Model call failed; switching to the reserve model. RunId={RunId} Agent={AgentName} FailedModel={FailedModel} ReserveProvider={ReserveProvider} ReserveModel={ReserveModel} Reserve={ReserveNumber}/{ReserveCount} SignedReasoningCleared={SignedReasoningCleared} ExceptionType={ExceptionType}",
                                    runId.Value, agent.Name, servedModelId ?? agent.ModelId, reserve.ProviderName, reserve.ModelId,
                                    fallbackIndex, fallbackClients.Count, reasoningCleared, ex.GetType().Name);
                                responseModelId = null;
                                resolvedServiceTier = null;
                                modelCall.RecordRetry();
                                sameModelRetries = 0;
                                servedProviderName = reserve.ProviderName;
                                servedModelId = reserve.ModelId;
                                callClient = new ProviderToolNameChatClient(reserve.Client);
                                callOptions = chatOptions.Clone();
                                callOptions.ModelId = reserve.ModelId;
                                if (skillToolCatalog is not null && !SupportsDeferredTools(reserve.Client, reserve.ModelId))
                                {
                                    // It would offer every declared tool: it gets only the active ones.
                                    callOptions.Tools = functions.Cast<AITool>().ToList();
                                }
                                await enumerator.DisposeAsync();
                                enumerator = callClient
                                    .GetStreamingResponseAsync(messages, callOptions, streamToken)
                                    .GetAsyncEnumerator(streamToken);
                                reserveSwitched = true;
                            }
                            catch (Exception ex) when (
                                fullContentBuilder.Length == 0
                                && toolCalls.Count == 0
                                && _contextLengthExceededDetector.IsContextLengthExceeded(ex))
                            {
                                // Nothing from this attempt has been streamed to
                                // the caller yet, so it is safe to discard the
                                // attempt and retry with a tighter budget. The
                                // event itself is yielded below, outside this
                                // catch — `yield return` cannot appear inside a
                                // catch clause.
                                if (compactionRetries >= _runtimeLimits.MaxContextCompactionRetries)
                                {
                                    contextLimitException = ex;
                                    break;
                                }

                                responseModelId = null;
                                resolvedServiceTier = null;
                                var tokensBeforeReactive = tokenCounter.CountTokens(messages);
                                var messageCountBeforeReactive = messages.Count;
                                var instructionTokens = tokenCounter.CountTokens(
                                    messages.Where(message => message.Role == ChatRole.System).ToArray());
                                // Relative to what was sent, not only to the budget: the estimate can run low, and a request that
                                // looks as if it fits would otherwise be sent again unchanged. The instructions are not counted in
                                // the share to remove, because they are not what gets removed.
                                var usualTarget = (int)(messageInputTokenBudget * 0.7);
                                var relativeTarget = instructionTokens + (int)(Math.Max(
                                    0, Math.Min(messageInputTokenBudget, tokensBeforeReactive) - instructionTokens) * 0.7);
                                var tighterTarget = Math.Max(
                                    128, usualTarget > instructionTokens ? Math.Min(usualTarget, relativeTarget) : relativeTarget);
                                List<ChatMessage> compacted;
                                using (ModelCallUsageScope.Begin(new ModelCallAttribution(
                                    tenantId, userId, sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(), runId.Value.ToString(), agent.Id.Value.ToString(), "context",
                        RootRunId: request.RootRunId?.Value.ToString(), AgentName: agent.Name, BrandId: request.BrandId)))
                                {
                                    compacted = (await contextCompactor.CompactAsync(
                                        messages,
                                        tighterTarget,
                                        contextBudget,
                                        tokenCounter,
                                        tenantId,
                                        cancellationToken)).ToList();
                                }
                                var tokensAfterReactive = tokenCounter.CountTokens(compacted);
                                contextLimitDetail = tokensAfterReactive < tokensBeforeReactive
                                    ? null
                                    : DescribeContextOverflow(
                                        instructionTokens, contextBudget.InputTokenBudget - messageInputTokenBudget,
                                        tokensBeforeReactive - instructionTokens, contextBudget.InputTokenBudget);
                                // The agent's instructions are never cut to get past a refusal, and neither is a request that the
                                // estimate says fits: the run says what is too large instead.
                                if (SystemCharacters(compacted) < SystemCharacters(messages)
                                    || (tokensBeforeReactive <= usualTarget && LastUserText(compacted) != LastUserText(messages)))
                                {
                                    contextLimitException = ex;
                                    contextLimitDetail = DescribeContextOverflow(
                                        instructionTokens, contextBudget.InputTokenBudget - messageInputTokenBudget,
                                        tokensBeforeReactive - instructionTokens, contextBudget.InputTokenBudget);
                                    break;
                                }

                                compactionRetries++;
                                modelCall.RecordRetry();
                                taskTokensRemoved += Math.Max(0, CurrentTurnTokens(messages) - CurrentTurnTokens(compacted));
                                ReportRemovedSpend();
                                messages = compacted;
                                ThinkingReplay.Reset(messages);
                                advisorUsedBeforeTurn = advisorUsed;
                                DeclareAdvisor(callOptions, Math.Min(advisorHeld, (await PlanAdvisorAsync()).Uses));
                                LariDiagnostics.RecordContextCompaction(reactive: true, CompactionStrategyLabel(contextBudget.Strategy));

                                await enumerator.DisposeAsync();
                                enumerator = callClient
                                    .GetStreamingResponseAsync(messages, callOptions, streamToken)
                                    .GetAsyncEnumerator(streamToken);

                                var builtEvent = CreateEvent(
                                    runId,
                                    await seq.NextAsync(),
                                    AgentRunEventType.ContextCompacted,
                                    $"Context compacted after a provider context-length error (attempt {compactionRetries}/{_runtimeLimits.MaxContextCompactionRetries}): {tokensBeforeReactive} -> {tokensAfterReactive} tokens.",
                                    tenantId)
                                    with
                                {
                                    Data = new ContextCompactionRecorded(
                                        tokensBeforeReactive,
                                        tokensAfterReactive,
                                        DroppedMessageCount: Math.Max(0, messageCountBeforeReactive - messages.Count),
                                        contextBudget.Strategy,
                                        Reactive: true)
                                };
                                reactiveCompactionEvent = await PublishEventAsync(builtEvent, context, cancellationToken);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                // The person stopped the run: what arrived is kept and accounted like any other answer.
                                modelCall.MarkCancelled();
                                break;
                            }
                            catch (Exception exception)
                            {
                                // The one log entry for this failure (the run end and the background dispatch skip a marked exception).
                                LogRunFailureOnce(
                                    exception,
                                    "Model stream failed. RunId={RunId} Agent={AgentName} Iteration={Iteration} OutputCharacters={OutputCharacters} ToolCalls={ToolCallCount}",
                                    runId.Value,
                                    agent.Name,
                                    loopCount + 1,
                                    fullContentBuilder.Length,
                                    toolCalls.Count);
                                // A provider failure (for example a 402 for its own credits, mapped to BudgetExceeded) published no event of its own.
                                exception.Data[ModelStreamFailureKey] = true;
                                if (fullContentBuilder.Length > 0 && toolCalls.Count == 0 && !closing)
                                {
                                    // Text was already shown: the run keeps it as an interrupted answer, and its end says so.
                                    exception.Data[PartialOutputKey] = fullContentBuilder.Length;
                                }

                                streamFailure = ExceptionDispatchInfo.Capture(exception);
                                modelCall.Fail(exception);
                                break;
                            }

                            if (reserveSwitched)
                            {
                                continue;
                            }

                            if (reactiveCompactionEvent is not null)
                            {
                                yield return reactiveCompactionEvent;
                                continue;
                            }

                            if (!hasNext)
                            {
                                break;
                            }

                            if (cancellationToken.IsCancellationRequested)
                            {
                                modelCall.MarkCancelled();
                                // Usage the provider already reported is billed whether or not the run was cancelled.
                                foreach (var pendingContent in enumerator.Current.Contents)
                                {
                                    if (pendingContent is UsageContent pendingUsage)
                                    {
                                        usage = pendingUsage.Details;
                                        // The tier rides on the same update as the usage: a cancelled priority call is billed at the priority price.
                                        resolvedServiceTier = PricingServiceTiers.Read(enumerator.Current.AdditionalProperties) ?? resolvedServiceTier;
                                        usagePartial = IsPartialUsage(enumerator.Current, pendingUsage);
                                    }
                                }

                                break;
                            }

                            var update = enumerator.Current;
                            modelCall.OnUpdate(update);
                            // A provider that switched models inside the call names the one that answered: that one is billed.
                            responseModelId = update.AdditionalProperties?.TryGetValue("lari.anthropic.fallback_model", out var servedBy) == true
                                && servedBy is string served ? served : responseModelId ?? update.ModelId;
                            finishReason = update.FinishReason?.Value ?? finishReason;
                            resolvedServiceTier = PricingServiceTiers.Read(update.AdditionalProperties) ?? resolvedServiceTier;
                            if (update.Text is { Length: > 0 })
                            {
                                fullContentBuilder.Append(update.Text);
                                DebugLog(
                                    "Output delta received. RunId={RunId} Agent={AgentName} Iteration={Iteration} DeltaCharacters={DeltaCharacters} TotalOutputCharacters={TotalOutputCharacters}",
                                    runId.Value,
                                    context.Agent.Name,
                                    loopCount + 1,
                                    update.Text.Length,
                                    fullContentBuilder.Length);
                                var deltaText = holdOutput ? null : update.Text;
                                if (deltaText is not null && coalesceInterval > TimeSpan.Zero)
                                {
                                    // The first chunk goes out at once; later ones wait for the interval or the size cap.
                                    if (pendingDelta.Length == 0)
                                    {
                                        pendingDeltaSince = System.Diagnostics.Stopwatch.GetTimestamp();
                                    }

                                    pendingDelta.Append(deltaText);
                                    deltaText = null;
                                    if (!firstDeltaPublished
                                        || pendingDelta.Length >= OutputDeltaCoalesceMaxCharacters
                                        || System.Diagnostics.Stopwatch.GetElapsedTime(pendingDeltaSince) >= coalesceInterval)
                                    {
                                        deltaText = pendingDelta.ToString();
                                        pendingDelta.Clear();
                                        firstDeltaPublished = true;
                                    }
                                }

                                if (deltaText is not null)
                                {
                                    var deltaEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, deltaText, tenantId)
                                        with
                                    { Data = deltaText };
                                    deltaEvent = await PublishEventAsync(deltaEvent, context, cancellationToken);
                                    yield return deltaEvent;
                                }
                            }

                            if (pendingDelta.Length > 0
                                && update.Contents.Any(content => content is FunctionCallContent or TextReasoningContent))
                            {
                                // Order is kept: the text that came before a reasoning block or a tool call is published before them.
                                var heldText = pendingDelta.ToString();
                                pendingDelta.Clear();
                                var heldEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, heldText, tenantId)
                                    with
                                { Data = heldText };
                                heldEvent = await PublishEventAsync(heldEvent, context, cancellationToken);
                                yield return heldEvent;
                            }

                            // The client left the refused blocks out of one request only: without this, every later round of the run
                            // sends them again and pays for the refusal again.
                            if (update.AdditionalProperties?.ContainsKey(ThinkingReplay.BlocksRefusedKey) == true)
                            {
                                ThinkingReplay.Reset(messages);
                            }

                            foreach (var content in update.Contents)
                            {
                                if (content is FunctionCallContent toolCall)
                                {
                                    // The closing call asks for a summary only: a tool call it still makes is dropped, never run.
                                    if (!closing)
                                    {
                                        toolCalls.Add(toolCall);
                                    }
                                }
                                else if (content is UsageContent usageContent)
                                {
                                    usage = usageContent.Details;
                                    usagePartial = IsPartialUsage(update, usageContent);
                                }
                                else if (content is TextReasoningContent reasoning)
                                {
                                    if (reasoning.AdditionalProperties?.TryGetValue(ServerManagedContext.CompactionBlockKey, out var summaryBlock) == true)
                                    {
                                        compactionBlock = summaryBlock?.ToString();
                                    }

                                    if (reasoning.AdditionalProperties?.TryGetValue(CodeExecutionConventions.TurnReplayKey, out var replayed) == true)
                                    {
                                        turnReplay = replayed?.ToString();
                                    }

                                    if (!string.IsNullOrEmpty(reasoning.ProtectedData))
                                    {
                                        reasoningProtectedData.Add(reasoning.ProtectedData);
                                    }

                                    if (reasoning.Text is { Length: > 0 })
                                    {
                                        reasoningText += reasoning.Text;
                                        if (holdOutput)
                                        {
                                            continue;
                                        }

                                        // ProtectedData is the provider's opaque, signed
                                        // reasoning blob — it is accumulated onto the
                                        // final assistant message for provider
                                        // round-trip (see below) but must never be
                                        // published on the event stream.
                                        var reasoningEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ReasoningDeltaProduced, reasoning.Text, tenantId)
                                            with
                                        { Data = reasoning.Text };
                                        reasoningEvent = await PublishEventAsync(reasoningEvent, context, cancellationToken);
                                        yield return reasoningEvent;
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        await enumerator.DisposeAsync();
                    }

                    fullContent = fullContentBuilder.ToString();
                    var generatedCharacters = fullContent.Length + reasoningText.Length;

                    if (holdOutput && generatedCharacters > 0)
                    {
                        // Nothing streams while the answer is held, so the person is told what is going on.
                        var checking = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputCheckStarted, "Checking the answer before showing it.", tenantId);
                        yield return await PublishEventAsync(checking, context, CancellationToken.None);
                    }

                    // The provider was already paid, so the check does not stop with the run's cancellation; each layer has its own limit.
                    var guardedOutput = await GuardOutputAsync(fullContent, context, runId, CancellationToken.None);
                    var guardedReasoning = await GuardOutputAsync(reasoningText, context, runId, CancellationToken.None);
                    if (holdOutput)
                    {
                        if (guardedReasoning.Codes.Length > 0 || guardedReasoning.Text != reasoningText)
                        {
                            // A signed reasoning block cannot be edited, so a reasoning that was changed or refused is left out whole.
                            reasoningText = string.Empty;
                            reasoningProtectedData.Clear();
                            turnReplay = null;
                            ThinkingReplay.Reset(messages);
                        }

                        fullContent = guardedOutput.Text;
                        if (guardedOutput.Codes.Length > 0)
                        {
                            withheldOutput = guardedOutput.Codes;
                            // Nothing a refused answer asked for runs.
                            toolCalls.Clear();
                            reasoningText = string.Empty;
                            reasoningProtectedData.Clear();
                            turnReplay = null;
                        }

                        if (reasoningText.Length > 0)
                        {
                            var heldReasoning = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ReasoningDeltaProduced, reasoningText, tenantId)
                                with
                            { Data = reasoningText };
                            yield return await PublishEventAsync(heldReasoning, context, CancellationToken.None);
                        }

                        pendingDelta.Clear().Append(fullContent);
                    }

                    if (pendingDelta.Length > 0)
                    {
                        // The end of the stream, a failure or a cancellation: what is still held is published, so no shown text is lost.
                        var lastText = pendingDelta.ToString();
                        pendingDelta.Clear();
                        var lastEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, lastText, tenantId)
                            with
                        { Data = lastText };
                        lastEvent = await PublishEventAsync(lastEvent, context, CancellationToken.None);
                        yield return lastEvent;
                    }

                    modelCall.StreamEnded();
                    modelCall.CaptureOutput(fullContent);

                    if (contextLimitException is not null)
                    {
                        modelCall.Fail(contextLimitException);
                        var contextWindowMessage =
                            $"The assembled prompt exceeded the model's context window after {compactionRetries} compaction attempt(s): {contextLimitException.Message}"
                            + (contextLimitDetail is null ? string.Empty : " " + contextLimitDetail);
                        var limitEvent = await FinishAsync(
                            runId, tenantId, AgentRunState.Failed, AgentRunEventType.ContextLimitExceeded, contextWindowMessage, contextWindowMessage);
                        if (limitEvent is not null)
                        {
                            yield return limitEvent;
                        }

                        yield break;
                    }

                    DebugLog(
                        "Model response received. RunId={RunId} Agent={AgentName} Iteration={Iteration} OutputCharacters={OutputCharacters} ReasoningCharacters={ReasoningCharacters} ToolCallCount={ToolCallCount} ToolCalls={ToolCalls} UsagePresent={UsagePresent}",
                        runId.Value,
                        agent.Name,
                        loopCount + 1,
                        fullContent.Length,
                        reasoningText.Length,
                        toolCalls.Count,
                        string.Join(",", toolCalls.Select(toolCall => $"{toolCall.Name}:{toolCall.CallId}")),
                        usage is not null);

                    // The counts of a call cut short by a cancellation stop at the last report, often one output token at the start of
                    // the answer: the text that did arrive is counted instead when it is larger. A call with no report at all stays
                    // recorded as unavailable.
                    if (cancellationToken.IsCancellationRequested && usage is not null && usagePartial
                        && generatedCharacters > 0)
                    {
                        var arrived = tokenCounter.CountTokens(fullContentBuilder + reasoningText);
                        if ((usage.OutputTokenCount ?? 0) < arrived)
                        {
                            usage.OutputTokenCount = arrived;
                            usageEstimated = true;
                        }
                    }

                    // A provider that reported no usage: the size of the call is taken now, before the answer joins the messages, so
                    // the tokens can be estimated below (about four characters per token) and the call still counts toward the budgets.
                    var unreportedSize = usage is null && (fullContent.Length > 0 || reasoningText.Length > 0 || toolCalls.Count > 0)
                        ? new UsageSizeHint(
                            SupportingModelCalls.CountCharacters(messages),
                            generatedCharacters + toolCalls.Sum(SupportingModelCalls.CountCharacters))
                        : (UsageSizeHint?)null;

                    // The provider counted this request with the model's own tokenizer: the estimate of the next runs learns from it.
                    // Counted before the answer joins the messages; a reserve model or a partial report says nothing about this one.
                    if (_contextOptions.CalibrateFromUsage && usage?.InputTokenCount is { } reportedInput && !usagePartial
                        && servedProviderName is null && servedModelId is null)
                    {
                        if (serverContext is null) _contextOptions.RecordInputUsage(
                            effectiveMetadata,
                            contextBudget.CharactersPerToken,
                            (long)ContextBudgetManager.EstimateTokens(messages, contextBudget.CharactersPerToken) + estimatedToolSchemaTokens,
                            reportedInput);
                    }

                    // Capture the assistant message. Ids are made unique first, so the message, the checkpoint
                    // and the results all carry the same ones. A closing call that said nothing (it only asked for a tool it
                    // may not use) adds no message: the runtime's own summary is stored instead, so no assistant message is empty.
                    // A run cancelled before anything was said leaves no assistant message.
                    var cancelledEmpty = cancellationToken.IsCancellationRequested && fullContent.Length == 0 && toolCalls.Count == 0;
                    if (streamFailure is null && !cancelledEmpty && !(closing && string.IsNullOrWhiteSpace(fullContent)))
                    {
                        toolCalls = NormalizeToolCallIds(toolCalls, loopCount, UsedToolCallIds(messages));
                        var assistantMessage = new ChatMessage(ChatRole.Assistant, fullContent);
                        if (reasoningText.Length > 0 || reasoningProtectedData.Count > 0 || compactionBlock is not null || turnReplay is not null)
                        {
                            // Preserved (not just streamed) so a provider that requires
                            // its signed reasoning block back on the next turn — e.g.
                            // Claude extended thinking followed by tool use — keeps
                            // working once this message round-trips through
                            // IChatMessageStore and back into `messages` above.
                            var signedReasoning = new TextReasoningContent(reasoningText)
                            {
                                ProtectedData = reasoningProtectedData.Count > 0 ? string.Concat(reasoningProtectedData) : null
                            };
                            ThinkingReplay.Stamp(signedReasoning, ThinkingReplay.Fingerprint(systemPrompt, requestTools));
                            if (compactionBlock is not null)
                            {
                                (signedReasoning.AdditionalProperties ??= [])[ServerManagedContext.CompactionBlockKey] = compactionBlock;
                            }

                            if (turnReplay is not null)
                            {
                                (signedReasoning.AdditionalProperties ??= [])[CodeExecutionConventions.TurnReplayKey] = turnReplay;
                            }

                            assistantMessage.Contents.Add(signedReasoning);
                        }
                        foreach (var tc in toolCalls) assistantMessage.Contents.Add(tc);
                        messages.Add(assistantMessage);

                        // Save Assistant Message
                        if (sessionId.HasValue && _messageStore != null)
                        {
                            await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                            {
                                TenantId = tenantId,
                                Content = string.IsNullOrEmpty(fullContent) ? null : fullContent,
                                AIContents = assistantMessage.Contents.ToList(),
                                RunId = runId.Value
                            }, CancellationToken.None);
                        }
                    }

                    // Resolve provider/model metadata once so per-model usage
                    // attribution is available even without a pricing service.
                    // A reserve model that answered is the one billed: its provider and model, never the main model's.
                    var providerName = servedProviderName ?? modelMetadata?.ProviderName ?? "unknown";
                    var modelId = responseModelId
                        ?? servedModelId
                        ?? (string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId)
                        ?? modelMetadata?.DefaultModelId
                        ?? "unknown";

                    if (unreportedSize is { } unreported)
                    {
                        // The row stays visible as an estimate: the metric and the warning say the provider reported nothing, the
                        // estimated tokens are what the budgets and the session totals count, and the ledger row is flagged estimated.
                        UnreportedUsageSignal.Record(_logger, providerName, modelId);
                        var estimatedInput = UsageEstimation.TokensFor(unreported.InputCharacters);
                        var estimatedOutput = UsageEstimation.TokensFor(unreported.OutputCharacters);
                        usage = new UsageDetails
                        {
                            InputTokenCount = estimatedInput,
                            OutputTokenCount = estimatedOutput,
                            TotalTokenCount = (long)estimatedInput + estimatedOutput,
                        };
                        usageEstimated = true;
                        // A call cut short by a cancellation is a lower bound; a stream failure is marked partial below.
                        usagePartial = cancellationToken.IsCancellationRequested;
                    }

                    if (usage is not null)
                    {
                        // Convert safely handling potential nulls and types
                        var inputTokens = (int)(usage.InputTokenCount ?? 0);
                        var outputTokens = (int)(usage.OutputTokenCount ?? 0);
                        var cacheReadTokens = (int?)(usage.CachedInputTokenCount) ?? 0;
                        // Cache writes have no UsageDetails field; providers report them as an additional count.
                        var cacheWriteTokens = ProviderUsage.CacheWriteTokens(usage);
                        var reasoningTokens = (int?)(usage.ReasoningTokenCount) ?? 0;

                        // Fetch pricing if service available
                        ModelPricing? pricing = null;
                        decimal? estimatedCost = null;

                        if (_pricingService != null)
                        {
                            // The price of the tier the provider served the call in (a Bedrock priority call is billed at the priority
                            // price); a tier without a price leaves the call unpriced, never at the standard rate.
                            pricing = (await _pricingService.GetPricingAsync(providerName, modelId, CancellationToken.None))
                                ?.ForServiceTier(resolvedServiceTier);
                        }

                        var cacheWrite1hTokens = ProviderUsage.CacheWrite1hTokens(usage);
                        var usageDetails = new TokenUsage(inputTokens, outputTokens, cacheReadTokens, CacheWriteTokens: cacheWriteTokens, ReasoningTokens: reasoningTokens, CacheWrite1hTokens: cacheWrite1hTokens);
                        if (pricing != null)
                        {
                            estimatedCost = _costCalculator.Calculate(usageDetails, pricing);
                            if (estimatedCost is { } modelCost && string.Equals(pricing.Currency, "USD", StringComparison.OrdinalIgnoreCase))
                            {
                                // A code execution container is billed apart from the tokens.
                                modelCost += ProviderUsage.ServerToolCost(usage);
                                estimatedCost = modelCost;
                                rootBudget.AddCost(modelCost);
                            }
                        }

                        // An advisor the model consulted is billed at its own price and recorded on a row of its own (its tokens are not in
                        // the call's counts), so token budgets count it and repricing reprices it.
                        var advisorTokens = ProviderUsage.AdvisorTokens(usage);
                        ModelPricing? advisorPricing = null;
                        decimal? advisorCost = null;
                        if (_pricingService != null && advisorTokens is not null)
                        {
                            advisorPricing = await _pricingService.GetPricingAsync(providerName, request.AdvisorModel!, CancellationToken.None);
                            if (advisorPricing is not null && _costCalculator.Calculate(advisorTokens, advisorPricing) is { } priced)
                            {
                                advisorCost = priced;
                                if (string.Equals(advisorPricing.Currency, "USD", StringComparison.OrdinalIgnoreCase)) rootBudget.AddCost(priced);
                            }
                        }

                        advisorUsed += ProviderUsage.AdvisorCalls(usage);
                        var advisorUnpriced = _pricingService is not null && advisorTokens is not null && advisorCost is null;
                        // What the call cost altogether, for the event and telemetry; the ledger and the session keep the two apart.
                        var callCost = advisorCost is not null && (pricing is null || string.Equals(pricing.Currency, advisorPricing!.Currency, StringComparison.OrdinalIgnoreCase))
                            ? (estimatedCost ?? 0m) + advisorCost
                            : estimatedCost;
                        var isPartialUsage = usagePartial || streamFailure is not null;
                        var isUnpriced = _pricingService is not null && pricing is null;
                        isUnpriced |= advisorUnpriced;
                        modelCall.RecordUsage(providerName, modelId, usage, callCost, pricing?.Currency, isUnpriced, isPartialUsage);
                        modelCall.Complete();
                        if (compactionBlock is not null)
                        {
                            // The provider summarized while answering: its summarizing step read the old context, the answer the new one.
                            var summarized = (int)(usage.AdditionalCounts?.GetValueOrDefault("compaction_input_tokens") ?? 0);
                            var kept = Math.Max(0, inputTokens - summarized);
                            LariDiagnostics.RecordContextCompaction(reactive: false, CompactionStrategyLabel(CompactionStrategy.ServerCompaction));
                            var serverCompacted = CreateEvent(
                                runId,
                                await seq.NextAsync(),
                                AgentRunEventType.ContextCompacted,
                                $"The provider summarized the earlier context: {summarized} -> {kept} tokens.",
                                tenantId)
                                with
                            {
                                Data = new ContextCompactionRecorded(
                                    summarized, kept, DroppedMessageCount: 0, CompactionStrategy.ServerCompaction, Reactive: false)
                            };
                            yield return await PublishEventAsync(serverCompacted, context, CancellationToken.None);
                        }

                        if (isUnpriced && UnpricedModelsWarned.TryAdd($"{providerName}|{modelId}", 0))
                        {
                            _logger?.LogWarning(
                                "Model {Model} has no price; its calls are recorded as unpriced. Add Modules:{Provider}:Pricing:{Model}.",
                                modelId, providerName, modelId);
                        }

                        var usageMessage = $"Input: {inputTokens} | Output: {outputTokens}";
                        if (servedModelId is not null)
                        {
                            usageMessage += $" | Reserve model: {providerName}/{modelId}";
                        }
                        if (cacheReadTokens > 0)
                        {
                            usageMessage += $" | Cache read: {cacheReadTokens}";
                        }

                        if (cacheWriteTokens > 0)
                        {
                            usageMessage += $" | Cache write: {cacheWriteTokens}";
                        }

                        if (Lari.AI.Runtime.Observability.Application.ModelCallTelemetry.CacheHitRatio(providerName, inputTokens, cacheReadTokens, cacheWriteTokens) is { } cacheHitRatio)
                        {
                            usageMessage += $" | Cache hit: {cacheHitRatio:P0}";
                        }

                        if (reasoningTokens > 0)
                        {
                            usageMessage += $" | Thinking: {reasoningTokens}";
                        }

                        if (callCost.HasValue)
                        {
                            usageMessage += $" | Est. Cost: {callCost:F6} {pricing?.Currency ?? "USD"}";
                        }

                        if (isUnpriced)
                        {
                            usageMessage += " | Cost: unpriced";
                        }

                        if (isPartialUsage)
                        {
                            // The call did not finish: these counts are the last the provider reported, a lower bound.
                            usageMessage += usageEstimated ? " | Partial (estimated)" : " | Partial (lower bound)";
                        }                        else if (usageEstimated)
                        {
                            usageMessage += " | Estimated (the provider reported no usage)";
                        }

                        var usageEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UsageRecorded, usageMessage, tenantId) with
                        {
                            Data = UsageRecordedData(usageDetails, callCost, pricing?.Currency ?? "USD", pricing)
                                    with { AdvisorCalls = ProviderUsage.AdvisorCalls(usage) is > 0 and var advisorCalls ? advisorCalls : null },
                            FinishReason = finishReason
                        };
                        // The provider already charged for this call, so the accounting below does not honour the run's
                        // cancellation: a caller that cancels right after the last chunk is still billed.
                        // Cost-tracking design: with many agents/runs
                        // committing usage against the SAME session in parallel, an
                        // atomic $inc on the session document still serializes
                        // every commit through MongoDB's per-document lock — the
                        // ledger insert below has no shared document to contend on,
                        // so it scales independently of how many agents write
                        // concurrently. It is always written, synchronously, as the
                        // durable source of truth for billing/analytics — never
                        // silently lost. It is written before the usage event is
                        // published, so a failing event bus cannot lose the row.
                        if (_ledgerWriter is not null && !string.IsNullOrEmpty(tenantId))
                        {
                            var callRow = new EmbeddingUsageRecord(
                                    Id: Guid.NewGuid(),
                                    TenantId: tenantId,
                                    Purpose: EmbeddingUsagePurpose.ChatCompletion,
                                    Tokens: usageDetails.TotalTokens,
                                    UserId: request.UserId,
                                    SessionId: sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(),
                                    RunId: runId.Value.ToString(),
                                    AgentId: agent.Id.Value.ToString(), AgentName: agent.Name, BrandId: request.BrandId,
                                    ModuleName: providerName,
                                    Model: modelId,
                                    Cost: estimatedCost,
                                    Currency: pricing?.Currency ?? "USD",
                                    Timestamp: DateTimeOffset.UtcNow,
                                    InputTokens: usageDetails.InputTokens,
                                    OutputTokens: usageDetails.OutputTokens,
                                    CacheReadTokens: usageDetails.CacheReadTokens,
                                    CacheWriteTokens: usageDetails.CacheWriteTokens,
                                    IsPartial: isPartialUsage,
                                    IsEstimated: usageEstimated,
                                    ReasoningTokens: usageDetails.ReasoningTokens,
                                    CacheWrite1hTokens: usageDetails.CacheWrite1hTokens,
                                    Executor: agent.ExecutionKind,
                                    RootRunId: request.RootRunId?.Value.ToString(),
                                    ServiceTier: resolvedServiceTier,
                                    PricedModel: pricing?.ModelName,
                                    ReportedCost: ProviderUsage.ReportedCost(usage),
                                    ServerToolCost: ProviderUsage.ServerToolCost(usage) is > 0 and var toolCost ? toolCost : null);
                            if (await _ledgerWriter.WriteWithOutcomeAsync(callRow, CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                            {
                                budgetReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                            }

                            if (advisorTokens is not null && await _ledgerWriter.WriteWithOutcomeAsync(callRow with
                                {
                                    Id = Guid.NewGuid(),
                                    Model = request.AdvisorModel,
                                    Tokens = advisorTokens.TotalTokens,
                                    InputTokens = advisorTokens.InputTokens,
                                    OutputTokens = advisorTokens.OutputTokens,
                                    CacheReadTokens = advisorTokens.CacheReadTokens,
                                    CacheWriteTokens = advisorTokens.CacheWriteTokens,
                                    ReasoningTokens = null,
                                    CacheWrite1hTokens = null,
                                    Cost = advisorCost,
                                    Currency = advisorPricing?.Currency ?? "USD",
                                    PricedModel = advisorPricing?.ModelName,
                                    ServiceTier = null,
                                    ReportedCost = null,
                                    ServerToolCost = null
                                }, CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                            {
                                budgetReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                            }
                        }

                        usageEvent = await PublishEventAsync(usageEvent, context, CancellationToken.None);
                        yield return usageEvent;

                        // The ChatSession's TotalUsage/TotalCost/ModelUsage are now a
                        // best-effort *cache* for fast reads (budget projection below,
                        // UI display), not the source of truth (the ledger write
                        // above is). The budget decision is made from a snapshot of
                        // that cache plus this call's own delta computed in memory —
                        // it does not read-your-writes across concurrent agents on
                        // the same session (two agents can both see the same
                        // slightly-stale cache and both proceed), which is the
                        // accepted trade-off for removing the shared-document
                        // bottleneck: a brief, small budget overshoot under heavy
                        // parallelism instead of every commit queueing on one lock.
                        if (sessionId.HasValue && _sessionStore != null)
                        {
                            var cachedSession = await _sessionStore.GetAsync(sessionId.Value, tenantId, CancellationToken.None);
                            if (cachedSession != null)
                            {
                                var projectedTokens = await SessionProcessedTokensAsync(cachedSession)
                                    + cachedSession.EmbeddingTokens
                                    + usageDetails.ProcessedTokens(TokenBudgetWeights.WeightFor(pricing))
                                    + (advisorTokens?.ProcessedTokens(TokenBudgetWeights.WeightFor(advisorPricing)) ?? 0);

                                LariException? budgetBreach = null;
                                if (_budgetService != null)
                                {
                                    try
                                    {
                                        await _budgetService.ValidateConversationUsageAsync(
                                            tenantId,
                                            request.UserId,
                                            agent.Id.Value.ToString(),
                                            projectedTokens,
                                            CancellationToken.None);
                                    }
                                    catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                                    {
                                        budgetBreach = ex;
                                    }
                                }

                                if (budgetBreach is not null)
                                {
                                    // The call was made and billed, so its usage is part of the conversation. It is recorded
                                    // before the run ends: the check ahead of the next call reads these totals, and without
                                    // this every retry would pay for the breaching call again.
                                    await UpdateSessionUsageCacheAsync(
                                        sessionId.Value, tenantId, providerName, modelId, usageDetails, estimatedCost ?? 0m, pricing?.Currency, isUnpriced);
                                    if (advisorTokens is not null)
                                    {
                                        await UpdateSessionUsageCacheAsync(
                                            sessionId.Value, tenantId, providerName, request.AdvisorModel!, advisorTokens, advisorCost ?? 0m, advisorPricing?.Currency, advisorUnpriced);
                                    }
                                    var exceededEvent = await FinishAsync(
                                        runId,
                                        tenantId,
                                        AgentRunState.Failed,
                                        AgentRunEventType.BudgetExceeded,
                                        budgetBreach.Message,
                                        budgetBreach.Message);
                                    if (exceededEvent is not null)
                                    {
                                        yield return exceededEvent;
                                    }

                                    yield break;
                                }

                                // Fire-and-forget: the cache converges eventually; the
                                // caller (and the run loop) never waits on it.
                                _ = UpdateSessionUsageCacheAsync(
                                    sessionId.Value, tenantId, providerName, modelId, usageDetails, estimatedCost ?? 0m, pricing?.Currency, isUnpriced);
                                if (advisorTokens is not null)
                                {
                                    _ = UpdateSessionUsageCacheAsync(
                                        sessionId.Value, tenantId, providerName, request.AdvisorModel!, advisorTokens, advisorCost ?? 0m, advisorPricing?.Currency, advisorUnpriced);
                                }
                            }
                        }
                        else if (_sessionStore is not null && ParentSessionOf(request) is { } parentSession)
                        {
                            // A delegated child has no session of its own: its usage is part of the parent's session, so the
                            // session screens show everything the conversation caused. The per-conversation cap is only checked
                            // for the session the request itself runs in.
                            _ = UpdateSessionUsageCacheAsync(
                                parentSession, tenantId, providerName, modelId, usageDetails, estimatedCost ?? 0m, pricing?.Currency, isUnpriced);
                            if (advisorTokens is not null)
                            {
                                _ = UpdateSessionUsageCacheAsync(
                                    parentSession, tenantId, providerName, request.AdvisorModel!, advisorTokens, advisorCost ?? 0m, advisorPricing?.Currency, advisorUnpriced);
                            }
                        }
                    }
                    else if (_ledgerWriter is not null
                        && !string.IsNullOrEmpty(tenantId)
                        && (streamFailure is null || fullContent.Length > 0 || toolCalls.Count > 0))
                    {
                        // The call was made and the provider reported no usage (or the stream broke before it did): the row is kept
                        // so the call is visible, with no tokens and no cost, flagged as unavailable. A failure before anything
                        // arrived is a refused request and writes nothing.
                        UnreportedUsageSignal.Record(_logger, providerName, modelId);
                        if (await _ledgerWriter.WriteWithOutcomeAsync(
                            new EmbeddingUsageRecord(
                                Id: Guid.NewGuid(),
                                TenantId: tenantId,
                                Purpose: EmbeddingUsagePurpose.ChatCompletion,
                                Tokens: 0,
                                UserId: request.UserId,
                                SessionId: sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(),
                                RunId: runId.Value.ToString(),
                                AgentId: agent.Id.Value.ToString(), AgentName: agent.Name, BrandId: request.BrandId,
                                ModuleName: providerName,
                                Model: modelId,
                                Cost: null,
                                Currency: "USD",
                                Timestamp: DateTimeOffset.UtcNow,
                                UsageUnavailable: true,
                                IsPartial: streamFailure is not null || cancellationToken.IsCancellationRequested,
                                Executor: agent.ExecutionKind,
                                RootRunId: request.RootRunId?.Value.ToString()),
                            CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                        {
                            budgetReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                        }
                    }

                    if (streamFailure is not null && !closing && fullContent.Length > 0 && toolCalls.Count == 0
                        && sessionId.HasValue && _messageStore != null && !cancellationToken.IsCancellationRequested)
                    {
                        // The answer broke off after text was shown: the text is kept, flagged as interrupted, so the conversation
                        // still shows what the person saw and the next turn can continue from it.
                        try
                        {
                            await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                            {
                                TenantId = tenantId,
                                Content = fullContent,
                                AIContents = [new TextContent(fullContent)],
                                RunId = runId.Value,
                                Metadata = { [ChatMessageKinds.InterruptedKey] = "true" }
                            }, CancellationToken.None);
                        }
                        catch (Exception storeFailure)
                        {
                            // The model's failure is the one to report, not a history write.
                            _logger?.LogWarning(storeFailure, "Could not store the interrupted answer of run {RunId}.", runId.Value);
                        }
                    }

                    modelCall.Complete();
                    if (closing && streamFailure is not null)
                    {
                        // The run already hit a limit: a failed closing call must not hide that. The runtime writes the summary.
                        _logger?.LogWarning(
                            "The closing model call of run {RunId} failed ({ErrorType}); the run ends with the runtime's own summary.",
                            runId.Value, streamFailure.SourceException.GetType().Name);
                        fullContent = string.Empty;
                    }
                    else
                    {
                        streamFailure?.Throw();
                    }
                }
                finally
                {
                    if (budgetHold is not null)
                    {
                        await _budgetService!.ReleaseReservationAsync(budgetHold, budgetReleaseMode, CancellationToken.None);
                    }

                    if (costHold is not null)
                    {
                        await _budgetService!.ReleaseGenerationReservationAsync(costHold, budgetReleaseMode, CancellationToken.None);
                    }
                }
            }
            else
            {
                // Prefer the durable round checkpoint. Falling back to the
                // last assistant message keeps pre-checkpoint runs resumable.
                if (resumeCheckpoint is { Calls.Count: > 0 })
                {
                    toolCalls.AddRange(resumeCheckpoint.Calls.Select(ToFunctionCallContent));
                }
                else
                {
                    var lastMsg = messages.LastOrDefault();
                    if (lastMsg is not null && lastMsg.Role == ChatRole.Assistant)
                    {
                        toolCalls.AddRange(lastMsg.Contents.OfType<FunctionCallContent>());
                    }
                }
                skipModelCall = false; // Next iteration will call the model normally
                resumePendingToolCalls = false;
            }

            taskTokensSpent += usage?.OutputTokenCount ?? 0;
            if (usage is not null) taskTokensSpent += ProviderUsage.AdvisorTokens(usage)?.OutputTokens ?? 0;
            // Server-side compaction may have taken consultations of this turn out of the history.
            if (compactionBlock is not null) advisorUsedBeforeTurn = advisorUsed;

            if (toolCalls.Count == 0
                && !closing
                && !cancellationToken.IsCancellationRequested
                && string.IsNullOrWhiteSpace(fullContent))
            {
                // An answer spent entirely on reasoning stops at the limit with no text: a setting to change, not a broken provider.
                var cutOff = IsCutOff(finishReason);
                var message = cutOff
                    ? OutputLimitMessage
                    : "The model returned no response or tool calls. No requested work was completed; check the model and provider configuration, or retry.";
                var failedEvent = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    message,
                    cutOff ? "Model reached its output limit without assistant text or tool calls." : "Model returned neither assistant text nor tool calls.",
                    data: new { reason = cutOff ? OutputLimitReason : "empty_model_response" },
                    finishReason: finishReason);
                if (failedEvent is not null)
                {
                    yield return failedEvent;
                }

                yield break;
            }

            if (toolCalls.Count == 0
                && !closing
                && withheldOutput.Length == 0
                && responseSchemaNode is not null
                && !cancellationToken.IsCancellationRequested
                && JsonSchemaSubset.Validate(responseSchemaNode, fullContent) is { } violation)
            {
                // The final answer is the model's last message and it has already been streamed and stored, so the raw
                // text stays available in the transcript. The run ends here and the model is not asked again: a retry
                // would hide the failure and spend a second call. The event carries the violation (a path, never the
                // value). The raw text goes to the log only, which the logging pipeline redacts.
                _logger?.LogWarning(
                    "Run {RunId} of agent {AgentName} ended: the final answer does not follow the response schema ({Violation}). RawOutput={RawOutput}",
                    runId.Value,
                    agent.Name,
                    violation,
                    fullContent.Length > 4000 ? fullContent[..4000] + "..." : fullContent);
                var schemaFailed = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    $"The final answer of agent '{agent.Name}' does not follow its response schema. {violation}",
                    StructuredOutputErrors.InvalidCode,
                    data: new
                    {
                        reason = StructuredOutputErrors.InvalidCode,
                        code = StructuredOutputErrors.InvalidCode,
                        violation,
                        outputCharacters = fullContent.Length
                    },
                    finishReason: finishReason);
                if (schemaFailed is not null)
                {
                    yield return schemaFailed;
                }

                yield break;
            }

            if (toolCalls.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                DebugLog(
                    "Execution loop stopping after model response. RunId={RunId} Agent={AgentName} Iteration={Iteration} Reason={Reason} Cancelled={Cancelled} OutputCharacters={OutputCharacters}",
                    runId.Value,
                    agent.Name,
                    loopCount + 1,
                    toolCalls.Count == 0 ? "no-tool-calls" : "cancellation-requested",
                    cancellationToken.IsCancellationRequested,
                    fullContent.Length);
                if (toolCalls.Count == 0)
                {
                    finalOutput = fullContent;
                }

                if (toolCalls.Count == 0 && agent.Outcome is not null && !closing && withheldOutput.Length == 0
                    && !cancellationToken.IsCancellationRequested)
                {
                    var canRevise = loopCount + 1 < maxIterations
                        && !(_runtimeLimits.MaxRootIterations is { } rootLimit && rootBudget.Iterations + 1 >= rootLimit);
                    var review = await ReviewOutcomeAsync(outcomeLoop, context, runId, seq, tenantId, sessionId, rootBudget,
                        fullContent, resumed, canRevise, cancellationToken);
                    foreach (var reviewEvent in review.Events)
                    {
                        yield return reviewEvent;
                    }

                    finalOutput = review.Best ?? finalOutput;

                    if (review.Feedback is not null)
                    {
                        loopCount++;
                        rootBudget.AddIteration();
                        messages.Add(review.Feedback);
                        var revisionEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ModelRequestStarted,
                            $"Revising the answer (Iteration {loopCount + 1}).", tenantId);
                        yield return await PublishEventAsync(revisionEvent, context, cancellationToken);
                        continue;
                    }
                }

                break;
            }

            // Execute tool calls
            DebugLog(
                "Tool round starting. RunId={RunId} Agent={AgentName} Iteration={Iteration} ToolCallCount={ToolCallCount} ToolCalls={ToolCalls}",
                runId.Value,
                agent.Name,
                loopCount + 1,
                toolCalls.Count,
                string.Join(",", toolCalls.Select(toolCall => $"{toolCall.Name}:{toolCall.CallId}")));
            // The trace names the tools (and the brand the run is pinned to) so an audit can read what was asked without the transcript.
            var toolRequestedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallRequested,
                $"Model requested {toolCalls.Count} tool {(toolCalls.Count == 1 ? "call" : "calls")}: {string.Join(", ", toolCalls.Select(toolCall => toolCall.Name).Distinct(StringComparer.Ordinal))}.", tenantId)
                with
            {
                Data = new
                {
                    tools = toolCalls.Select(toolCall => new { callId = toolCall.CallId, name = toolCall.Name }).ToArray(),
                    brandId = request.BrandId,
                    channelId = request.ChannelId
                }
            };
            toolRequestedEvent = await PublishEventAsync(toolRequestedEvent, context, cancellationToken);
            yield return toolRequestedEvent;

            var toolResultMessage = new ChatMessage(ChatRole.Tool, "");
            var completedToolResults = isResumingCheckpointedRound
                ? resumeCheckpoint!.CompletedCalls.ToList()
                : [];
            if (isResumingCheckpointedRound && resumeCheckpoint is { ToolCallCount: null })
            {
                // A checkpoint written before the run-wide counters were persisted: the
                // completed calls of the round are the only record of what ran.
                totalToolCalls = completedToolResults.Count(result =>
                    !delegateFunctionsByName.ContainsKey(result.ToolName));
                totalDelegations = completedToolResults.Count(result =>
                    delegateFunctionsByName.ContainsKey(result.ToolName));
            }
            var completedById = completedToolResults
                .ToDictionary(result => result.CallId, StringComparer.Ordinal);
            // The delegations of this round that were checked or started together, by call id, until the loop has taken each of them.
            var settledDelegations = new Dictionary<string, DelegationGroupMember>(StringComparer.Ordinal);
            var checkpointCalls = toolCalls
                .Select(call => new ToolCallCheckpointEntry(
                    call.CallId,
                    call.Name,
                    JsonSerializer.Serialize(call.Arguments)))
                .ToArray();

            // The durable state of this round. It carries the run-wide counters, so a pause and its
            // resume agree on how much of MaxIterations, MaxToolCalls and MaxChildAgents was used.
            ToolCallCheckpoint BuildCheckpoint(
                string? waitingForApprovalCallId = null,
                ToolCallDelegationWait? waitingForDelegation = null,
                string? transcriptJson = null,
                IReadOnlyList<ToolCallDelegationWait>? siblingDelegations = null)
                => new(
                    checkpointCalls,
                    completedToolResults.ToArray(),
                    WaitingForApprovalCallId: waitingForApprovalCallId,
                    CreatedAt: resumeCheckpoint?.CreatedAt ?? DateTimeOffset.UtcNow,
                    ToolCallCount: totalToolCalls,
                    DelegationCount: totalDelegations,
                    IterationCount: loopCount,
                    WaitingForDelegation: waitingForDelegation,
                    TranscriptJson: transcriptJson,
                    BrandId: request.BrandId,
                    ChannelId: request.ChannelId,
                    RootBudget: rootBudget.Snapshot())
                {
                    SiblingDelegations = siblingDelegations,
                    TaskTokensSpent = taskTokensSpent,
                    CallsByTool = callsByTool.Count == 0 ? null : new Dictionary<string, int>(callsByTool),
                    TaskTokensRemoved = taskTokensRemoved,
                    RetainTranscript = request.RetainTranscript,
                    ReasoningEffortOverride = request.ReasoningEffortOverride,
                    AdvisorModel = request.AdvisorModel,
                    AdvisorMaxUses = request.AdvisorMaxUses,
                    AdvisorUses = advisorUsed,
                    AdvisorUsesBeforeTurn = advisorUsedBeforeTurn
                };

            // The answer of a finished delegated child as the parent reads it: bounded like the output of any tool.
            async ValueTask<string> MaterializeDelegationAnswerAsync(DelegationGroupMember member)
            {
                var materialized = await _toolOutputMaterializer.MaterializeAsync(
                    member.Context,
                    member.Outcome!.Answer,
                    contextBudget.MaxToolResponseCharacters,
                    ToolResponseLimits.DefaultMaxLines,
                    cancellationToken);
                // Added after the cut of a long answer, so the id is never lost.
                return agent.AllowDelegationContinuation && member.Outcome.ChildRunId != AgentRunId.Empty
                    ? materialized + ContinuationNote(member.Outcome.ChildRunId)
                    : materialized;
            }

            if (!isResumingCheckpointedRound || resumeCheckpoint is null)
            {
                await SaveCheckpointAsync(runId, BuildCheckpoint(), cancellationToken);
            }

            async ValueTask RecordCheckpointResultAsync(
                string callId,
                string toolName,
                string response,
                bool isError,
                bool rejected = false)
            {
                if (completedById.ContainsKey(callId))
                {
                    return;
                }

                var checkpointResult = new ToolCallCheckpointResult(
                    callId,
                    toolName,
                    response,
                    isError,
                    rejected);
                completedToolResults.Add(checkpointResult);
                completedById[callId] = checkpointResult;
                await SaveCheckpointAsync(runId, BuildCheckpoint(), cancellationToken);
            }

            ToolInvocationContext NewInvocationContext(FunctionCallContent call, string callArgumentsJson)
                => new(
                    call.CallId,
                    call.Name,
                    callArgumentsJson,
                    runId,
                    tenantId)
                {
                    UserId = userId,
                    SessionId = sessionId?.ToString() ?? string.Empty,
                    WorkspaceSessionId = request.WorkspaceSessionId,
                    RootRunId = request.RootRunId,
                    BrandId = request.BrandId,
                    PermissionCeiling = request.PermissionCeiling,
                    ChannelId = request.ChannelId,
                    InputOrigin = request.InputOrigin,
                    ParentChatClientName = agent.ChatClientName,
                    ParentModelId = agent.ModelId
                };

            // The leading read-only calls of the round start together (up to MaxParallelToolCalls at a time); the loop below still takes
            // them in the order the model asked, so the events, the results and the checkpoint keep that order. The first call that
            // writes, needs a decision, costs money, delegates or asks the user ends the group, and everything after it runs in order.
            await using var prefetch = new ToolRoundPrefetch(context.Limits.MaxParallelToolCalls, cancellationToken);
            if (!isResumingCheckpointedRound
                && toolCalls.Count > 1
                && context.Limits.MaxParallelToolCalls > 1
                && limitReason is null
                && !CheckToolCallLimits())
            {
                var prefetchBudget = Math.Min(
                    maxToolCalls - totalToolCalls,
                    _runtimeLimits.MaxRootToolCalls is { } rootCap ? rootCap - rootBudget.ToolCalls : int.MaxValue);
                foreach (var candidate in toolCalls)
                {
                    if (prefetchBudget-- <= 0
                        || completedById.ContainsKey(candidate.CallId)
                        || delegateFunctionsByName.ContainsKey(candidate.Name)
                        // A limited tool is counted call by call, so none of its calls starts early.
                        || agent.FindToolLimit(candidate.Name)?.MaxCalls is not null
                        || (offersUserQuestions && string.Equals(candidate.Name, UserQuestionTool.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        break;
                    }

                    var candidateDescriptor = await ResolveToolDescriptorAsync(agent, candidate.Name, tenantId, cancellationToken);
                    if (candidateDescriptor is not { Risk: ToolRisk.ReadOnly, IsPaid: false, EffectiveRequiresApproval: false, ExecutionMode: ToolExecutionMode.Inline })
                    {
                        break;
                    }

                    var candidatePrepared = await _toolPipeline.PrepareAsync(
                        new ToolCallRequest(NewInvocationContext(candidate, JsonSerializer.Serialize(candidate.Arguments)), ToolCallOrigin.ModelLoop)
                        {
                            Agent = agent,
                            VisibleToolNames = functions.Select(function => function.Name).ToArray(),
                            MaxInlineCharacters = contextBudget.MaxToolResponseCharacters,
                            TurnTimeLimit = ToolTimeLimit(agent, candidate.Name, context.Limits)
                        },
                        cancellationToken);
                    prefetch.Add(
                        candidate.CallId,
                        candidatePrepared,
                        candidatePrepared.Status is ToolCallStatus.Ready
                            ? token => _toolPipeline.InvokeAsync(candidatePrepared, token)
                            : null);
                }
            }

            foreach (var toolCall in toolCalls)
            {
                if (completedById.TryGetValue(toolCall.CallId, out var completedCheckpoint))
                {
                    // This call was completed before an approval pause. Do
                    // not invoke it or emit a second completion event on resume.
                    toolResultMessage.Contents.Add(
                        new FunctionResultContent(toolCall.CallId, completedCheckpoint.Response));
                    if (completedCheckpoint.Rejected
                        && (request.ParentRunId is not null || delegateFunctionsByName.ContainsKey(toolCall.Name)))
                    {
                        // A rejection decided before a pause (or handed up by a delegated child) still stops this run.
                        haltAfterRound ??= delegateFunctionsByName.ContainsKey(toolCall.Name)
                            ? completedCheckpoint.Response
                            : RejectionText(language, agent.Name, toolCall.Name, null, null);
                    }

                    continue;
                }

                if (isResumingCheckpointedRound
                    && resumeCheckpoint?.UserQuestion is { Response: { } response } asked
                    && string.Equals(asked.CallId, toolCall.CallId, StringComparison.Ordinal))
                {
                    // The user answered, skipped or let the question expire: that is the result of the call. It was counted when it paused.
                    var responseText = UserQuestionRules.FormatResult(asked.Questions, response);
                    if (QuestionsAreSpent(request))
                    {
                        var noted = JsonNode.Parse(responseText)!.AsObject();
                        noted["note"] = SpentQuestionsNote;
                        responseText = noted.ToJsonString(SpentQuestionsJson);
                    }
                    var answeredStart = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallStarted,
                        $"Starting tool '{toolCall.Name}' ({toolCall.CallId}).", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = UserQuestionTool.Descriptor.Annotation,
                            annotationText = UserQuestionTool.Descriptor.Annotation
                        }
                    };
                    answeredStart = await PublishEventAsync(answeredStart, context, cancellationToken);
                    yield return answeredStart;
                    var answeredEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) completed.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = UserQuestionTool.Descriptor.Annotation,
                            annotationText = UserQuestionTool.Descriptor.Annotation,
                            result = responseText,
                            isError = false
                        }
                    };
                    answeredEvent = await PublishEventAsync(answeredEvent, context, cancellationToken);
                    yield return answeredEvent;
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeOk);
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, responseText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, responseText, isError: false);
                    continue;
                }

                if (haltAfterRound is not null && !settledDelegations.ContainsKey(toolCall.CallId))
                {
                    var haltSkipped = "Not run: the work was stopped because a reviewer rejected a tool call.";
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, haltSkipped));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, haltSkipped, isError: true);
                    continue;
                }

                if (limitReason is not null && !settledDelegations.ContainsKey(toolCall.CallId))
                {
                    // A limit was reached earlier in this round: the call is not run, but it still gets a result, so the
                    // transcript stays valid for the closing call.
                    var skippedText = $"Not run: {limitMessage} Do not call more tools; write the final answer.";
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, skippedText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, skippedText, isError: true);
                    continue;
                }

                if (toolCall.Name == RecallMemoryFunction.FunctionName
                    && _memoryContextInjector is not null
                    && functions.Any(function => function is RecallMemoryFunction))
                {
                    // The model asked on its own: the same search, under the same scope and guard. Like the recall the runtime
                    // writes itself it is not a tool call of the run, so no approval, hook or count applies.
                    var recalled = await _memoryContextInjector.BuildMemoryContextAsync(
                        tenantId, userId, LargeInputNotice.PlainText(canonicalInput), sessionId?.ToString(), agent.Id, cancellationToken,
                        previousUserInput: recallPreviousInput);
                    recalled = await GuardRecalledAsync(recalled, context, runId, cancellationToken);
                    var recalledText = recalled?.Text ?? "No saved memory is relevant.";
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, recalledText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, recalledText, isError: false);
                    continue;
                }

                if (delegateFunctionsByName.TryGetValue(toolCall.Name, out var delegateFunction))
                {
                    if (!settledDelegations.ContainsKey(toolCall.CallId))
                    {
                        // The leading delegation calls of the round start together, up to MaxParallelDelegations at a time. Each call
                        // is checked in the order it was asked (and the events of a refusal are published then); the children that
                        // pass run at once, their events reach the stream as they are produced, and the loop goes on when every one
                        // of them has finished or paused. Results and the checkpoint keep the order the model asked.
                        var groupCalls = new List<FunctionCallContent>();
                        for (var groupIndex = toolCalls.IndexOf(toolCall);
                            groupIndex >= 0 && groupIndex < toolCalls.Count && groupCalls.Count < Math.Max(1, context.Limits.MaxParallelDelegations);
                            groupIndex++)
                        {
                            var groupCandidate = toolCalls[groupIndex];
                            if (completedById.ContainsKey(groupCandidate.CallId)
                                || !delegateFunctionsByName.ContainsKey(groupCandidate.Name))
                            {
                                break;
                            }

                            groupCalls.Add(groupCandidate);
                        }

                        var group = new List<DelegationGroupMember>();
                        var groupEvents = Channel.CreateBounded<AgentRunEvent>(
                            new BoundedChannelOptions(256)
                            {
                                SingleReader = true,
                                SingleWriter = false,
                                FullMode = BoundedChannelFullMode.Wait
                            });
                        foreach (var groupCall in groupCalls)
                        {
                            var binding = await BindDelegationAsync(
                                delegateFunctionsByName[groupCall.Name], delegateFunctionsByName.Values, agent, runId, tenantId, groupCall,
                                cancellationToken);
                            var groupFunction = binding.Function;
                            DebugLog(
                                "Delegation tool call received. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} TargetAgentId={TargetAgentId} DelegationDepth={DelegationDepth} TaskCharacters={TaskCharacters}",
                                runId.Value,
                                agent.Name,
                                groupCall.Name,
                                groupCall.CallId,
                                groupFunction.TargetAgentId.Value,
                                context.Request.DelegationDepth,
                                GetStringArgumentLength(groupCall.Arguments, "task"));

                            var targetAgent = await _agentRegistry.GetAsync(
                                groupFunction.TargetAgentId,
                                tenantId,
                                null,
                                cancellationToken);
                            var delegationContext = new ToolInvocationContext(
                                groupCall.CallId,
                                groupCall.Name,
                                JsonSerializer.Serialize(groupCall.Arguments),
                                runId,
                                tenantId)
                            {
                                UserId = userId,
                                SessionId = sessionId?.ToString() ?? string.Empty,
                                BrandId = request.BrandId,
                                PermissionCeiling = request.PermissionCeiling,
                                ChannelId = request.ChannelId,
                                InputOrigin = request.InputOrigin,
                                ParentChatClientName = agent.ChatClientName,
                                ParentModelId = agent.ModelId
                            };
                            var member = new DelegationGroupMember(
                                groupCall,
                                groupFunction,
                                delegationContext,
                                targetAgent?.Name ?? groupFunction.TargetAgentId.Value.ToString(),
                                group);
                            group.Add(member);
                            settledDelegations[groupCall.CallId] = member;
                            if (binding.Refusal is { } unbound)
                            {
                                var unboundEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted, unbound, tenantId)
                                    with
                                {
                                    Data = new { toolCallId = groupCall.CallId, toolName = groupCall.Name, isError = true }
                                };
                                unboundEvent = await PublishEventAsync(unboundEvent, context, cancellationToken);
                                yield return unboundEvent;
                                member.Refusal = unbound;
                                continue;
                            }

                            if (targetAgent is null
                                || !await _toolExposurePolicy.CanRunAgentAsync(
                                    targetAgent,
                                    delegationContext,
                                    cancellationToken))
                            {
                                var deniedMessage = targetAgent is null
                                    ? $"Delegation denied: target agent '{member.TargetName}' is no longer available."
                                    : $"Authorization denied: the requesting user is not permitted to execute delegated agent '{member.TargetName}'.";
                                DebugLog(
                                    "Delegation denied. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} TargetAgentId={TargetAgentId} TargetFound={TargetFound}",
                                    runId.Value,
                                    agent.Name,
                                    groupCall.Name,
                                    groupCall.CallId,
                                    groupFunction.TargetAgentId.Value,
                                    targetAgent is not null);
                                var deniedEvent = CreateEvent(
                                    runId,
                                    await seq.NextAsync(),
                                    AgentRunEventType.ToolAuthorizationDenied,
                                    deniedMessage,
                                    tenantId)
                                    with
                                {
                                    Data = new
                                    {
                                        toolCallId = groupCall.CallId,
                                        toolName = groupCall.Name,
                                        arguments = groupCall.Arguments,
                                        targetAgentId = groupFunction.TargetAgentId.Value,
                                        targetAgentName = targetAgent?.Name,
                                        isError = true
                                    }
                                };
                                deniedEvent = await PublishEventAsync(deniedEvent, context, cancellationToken);
                                yield return deniedEvent;
                                member.Refusal = deniedMessage;
                                continue;
                            }

                            if (totalDelegations >= context.Limits.MaxChildAgents)
                            {
                                DebugLog(
                                    "Delegation rejected by child-agent limit. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} CurrentDelegations={CurrentDelegations} MaxChildAgents={MaxChildAgents}",
                                    runId.Value,
                                    agent.Name,
                                    groupCall.Name,
                                    groupCall.CallId,
                                    totalDelegations,
                                    context.Limits.MaxChildAgents);
                                var childLimitEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                                    $"Delegation to agent '{groupFunction.TargetAgentId.Value}' rejected: max child agents ({context.Limits.MaxChildAgents}) reached.",
                                    tenantId)
                                    with
                                {
                                    Data = new
                                    {
                                        toolCallId = groupCall.CallId,
                                        toolName = groupCall.Name,
                                        targetAgentId = groupFunction.TargetAgentId.Value,
                                        targetAgentName = targetAgent?.Name,
                                        isError = true
                                    }
                                };
                                childLimitEvent = await PublishEventAsync(childLimitEvent, context, cancellationToken);
                                yield return childLimitEvent;
                                member.Refusal = $"Delegation rejected: max child agents ({context.Limits.MaxChildAgents}) reached.";
                                continue;
                            }

                            totalDelegations++;

                            var task = StringArgument(groupCall, binding.Options?.Continues is null ? "task" : "message");

                            member.Invocation = ExecuteDelegationAsync(
                                context,
                                seq,
                                runId,
                                tenantId,
                                userId,
                                groupFunction.TargetAgentId,
                                member.TargetName,
                                groupCall.CallId,
                                task,
                                groupEvents.Writer,
                                cancellationToken,
                                completeWriter: false,
                                options: binding.Options);
                        }

                        var groupInvocations = group.Where(member => member.Invocation is not null).Select(member => member.Invocation!).ToArray();
                        var groupSettled = Task.WhenAll(groupInvocations);
                        _ = groupSettled.ContinueWith(
                            _ => groupEvents.Writer.TryComplete(),
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        await foreach (var delegationEvent in groupEvents.Reader.ReadAllAsync(cancellationToken))
                        {
                            yield return delegationEvent;
                        }

                        await groupSettled;
                        foreach (var member in group.Where(member => member.Invocation is not null))
                        {
                            member.Outcome = await member.Invocation!;
                        }
                    }

                    var settled = settledDelegations[toolCall.CallId];
                    if (settled.Refusal is { } refusalText)
                    {
                        toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, refusalText));
                        await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, refusalText, isError: true);
                        continue;
                    }

                    var outcome = settled.Outcome!;

                    DebugLog(
                        "Delegation finished. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} TargetAgent={TargetAgentName} ChildRunId={ChildRunId} Status={Status} AnswerCharacters={AnswerCharacters}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        settled.TargetName,
                        outcome.ChildRunId.Value,
                        outcome.Status,
                        outcome.Answer.Length);

                    if (outcome.IsPending)
                    {
                        // The child waits for an approval or an answer, so this run has no answer yet. It pauses on the delegated
                        // run and resumes with the child's result once that run has finished. When the round ran several delegations
                        // together, every one still waiting is part of the pause, and the ones that already finished have their
                        // result recorded first, so none of them runs again.
                        var pendingMembers = settled.Group.Where(member => member.Outcome is { IsPending: true }).ToList();
                        foreach (var sibling in settled.Group)
                        {
                            if (sibling.Outcome is { IsPending: true } || completedById.ContainsKey(sibling.Call.CallId))
                            {
                                continue;
                            }

                            await RecordCheckpointResultAsync(
                                sibling.Call.CallId,
                                sibling.Call.Name,
                                sibling.Refusal ?? await MaterializeDelegationAnswerAsync(sibling),
                                isError: sibling.Refusal is not null || sibling.Outcome!.Status is not AgentRunState.Completed);
                        }

                        string? delegationTranscriptJson = null;
                        if (!durableHistory)
                        {
                            var capture = await CapturePausedTranscriptAsync(messages, runId, tenantId);
                            if (capture.Failure is not null || capture.Json is null)
                            {
                                if (capture.Failure is not null)
                                {
                                    yield return capture.Failure;
                                }

                                yield break;
                            }

                            delegationTranscriptJson = capture.Json;
                        }

                        await SaveCheckpointAsync(
                            runId,
                            BuildCheckpoint(
                                waitingForDelegation: new ToolCallDelegationWait(pendingMembers[0].Call.CallId, pendingMembers[0].Outcome!.ChildRunId),
                                siblingDelegations: pendingMembers.Count > 1
                                    ? pendingMembers.Skip(1).Select(member => new ToolCallDelegationWait(member.Call.CallId, member.Outcome!.ChildRunId)).ToArray()
                                    : null,
                                transcriptJson: delegationTranscriptJson),
                            cancellationToken);

                        // Same order as an approval pause: the state is visible before a child can hand its result over.
                        await _runStore.UpdateStateAsync(runId, outcome.Status, cancellationToken);

                        // A child may have finished after it paused and before this run recorded its pause (on this node or
                        // another). Its terminal state is stored, so look for it now. When every child is terminal, claim this run
                        // back and continue with their results; when the claim is lost, a child's side claimed first and continues
                        // this run. When only some are terminal, the hand-over of one of them folds all the finished ones into the
                        // checkpoint and the run keeps waiting for the rest.
                        var pendingRuns = new List<(DelegationGroupMember Member, AgentRun? Run)>();
                        foreach (var pendingMember in pendingMembers)
                        {
                            pendingRuns.Add((pendingMember, await _runStore.GetAsync(pendingMember.Outcome!.ChildRunId, tenantId, CancellationToken.None)));
                        }

                        var finishedRuns = pendingRuns.Where(pair => pair.Run is not null && AgentRunTransitions.IsTerminal(pair.Run.State)).ToList();
                        if (finishedRuns.Count < pendingRuns.Count)
                        {
                            if (finishedRuns.Count > 0)
                            {
                                var (finishedMember, finishedRun) = finishedRuns[0];
                                var (finishedAnswer, finishedReason, _, _) = await ReadRunOutcomeAsync(finishedMember.Outcome!.ChildRunId);
                                await foreach (var handOver in ResumeWaitingParentAsync(
                                    runId,
                                    finishedMember.Outcome.ChildRunId,
                                    finishedRun!.State,
                                    finishedAnswer,
                                    tenantId,
                                    cancellationToken,
                                    childRejected: finishedRun.State == AgentRunState.Cancelled && finishedReason == ApprovalRejectedReason))
                                {
                                    yield return handOver;
                                }
                            }
                            else if (pendingRuns[0].Run is { } firstRun && AgentRunTransitions.IsPaused(firstRun.State) && firstRun.State != outcome.Status)
                            {
                                await AlignWaitingAncestorsAsync(firstRun);
                            }

                            yield break; // End the stream here. A delegated child's completion resumes this run.
                        }

                        var claimedBack = true;
                        try
                        {
                            await _runStore.UpdateStateAsync(
                                runId,
                                AgentRunState.Running,
                                CancellationToken.None,
                                expectedFrom: outcome.Status);
                        }
                        catch (InvalidOperationException)
                        {
                            claimedBack = false;
                        }

                        if (!claimedBack)
                        {
                            yield break;
                        }

                        foreach (var (finishedMember, finishedRun) in pendingRuns)
                        {
                            var (childAnswer, childReason, childCutOff, childUserAnswers) = await ReadRunOutcomeAsync(finishedMember.Outcome!.ChildRunId);
                            var childWasRejected = finishedRun!.State == AgentRunState.Cancelled && childReason == ApprovalRejectedReason;
                            finishedMember.Outcome = new DelegationOutcome(
                                finishedMember.Function.TargetAgentId,
                                finishedMember.Outcome.ChildRunId,
                                finishedRun.State,
                                childWasRejected ? childAnswer : DescribeDelegationResult(finishedRun.State, childAnswer)
                                    + (childCutOff && finishedRun.State == AgentRunState.Completed ? CutOffAnswerNote : string.Empty)
                                    + childUserAnswers);
                            if (childWasRejected)
                            {
                                haltAfterRound ??= childAnswer;
                            }
                        }

                        outcome = settled.Outcome!;
                    }

                    // The child's answer is bounded like the output of any tool: a long one is saved to a file and the parent
                    // reads a short text that points to it, so one delegation cannot fill the parent's context.
                    var delegationAnswer = await MaterializeDelegationAnswerAsync(settled);
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, delegationAnswer));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        delegationAnswer,
                        outcome.Status is not AgentRunState.Completed);
                    continue;
                }

                if (CheckToolCallLimits())
                {
                    var skippedText = $"Not run: {limitMessage} Do not call more tools; write the final answer.";
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, skippedText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, skippedText, isError: true);
                    continue;
                }

                string? repeatNote = null;
                // A tool marked as polling (a job status, a queue length) is meant to be called again with the same arguments.
                var pollingTool = (await ResolveToolDescriptorAsync(agent, toolCall.Name, tenantId, cancellationToken))?.IsPolling == true;
                switch (repeatedCalls.Register(toolCall.Name, toolCall.Arguments, pollingTool))
                {
                    case RepeatedToolCallVerdict.Warn:
                        repeatNote = "\n\n[Note: this is the same call with the same arguments as the one just before it. Repeating it will not give a different result; try another approach, or write the final answer.]";
                        break;
                    case RepeatedToolCallVerdict.Stop:
                        TripLimit(
                            "repeated_tool_call",
                            LimitNotice(language, RuntimeNoticeCodes.RepeatedToolCall, $"Run stopped: the same tool call ('{toolCall.Name}' with the same arguments) was repeated {RepeatedToolCallTracker.StopAfter} times in a row.", RepeatedToolCallTracker.StopAfter),
                            RepeatedToolCallTracker.StopAfter);
                        var repeatedText = $"Not run: {limitMessage} Do not call more tools; write the final answer.";
                        toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, repeatedText));
                        await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, repeatedText, isError: true);
                        continue;
                }

                var argumentsJson = JsonSerializer.Serialize(toolCall.Arguments);
                DebugLog(
                    "Regular tool call received. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} ArgumentKeys={ArgumentKeys} TotalToolCalls={TotalToolCalls}",
                    runId.Value,
                    agent.Name,
                    toolCall.Name,
                    toolCall.CallId,
                    string.Join(",", toolCall.Arguments?.Keys ?? []),
                    totalToolCalls);
                var invocationContext = NewInvocationContext(toolCall, argumentsJson);
                // Resolve, validate, authorize and approve in the shared pipeline. A decision already taken for this
                // call (the run is resuming after an approval) is handed to it; everything it refuses is reported here.
                ToolCallApproval? approvalDecision = null;
                if (isResumingCheckpointedRound
                    && resumeCheckpoint is { ApprovalGranted: { } granted }
                    && string.Equals(
                        resumeCheckpoint.WaitingForApprovalCallId,
                        toolCall.CallId,
                        StringComparison.Ordinal))
                {
                    approvalDecision = new ToolCallApproval(
                        granted,
                        resumeCheckpoint.ApprovalReason,
                        resumeCheckpoint.ApprovalDecidedBy)
                    {
                        Values = resumeCheckpoint.ApprovalValues,
                        TermsHash = resumeCheckpoint.ApprovalTermsHash
                    };

                    // The decision was published as ApprovalDecided by the approval route; the replica that resumes the
                    // run hands it to the hooks of this event type (once: the checkpoint is consumed by this resume).
                    await RunHooksOnlyAsync(
                        CreateEvent(
                            runId,
                            0,
                            AgentRunEventType.ApprovalDecided,
                            $"Tool call {toolCall.CallId} {(granted ? "approved" : "rejected")}.",
                            tenantId) with
                        {
                            Data = new
                            {
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                decision = granted ? "approved" : "rejected",
                                decidedBy = resumeCheckpoint.ApprovalDecidedBy,
                                reason = granted ? null : resumeCheckpoint.ApprovalReason
                            }
                        },
                        context,
                        cancellationToken);
                }

                // A call of the leading read-only group was prepared (and perhaps started) before the loop reached it.
                Task<ToolCallResult>? prefetchedInvocation = null;
                var prepared = prefetch.TryTake(toolCall.CallId, out var prefetchedCall, out prefetchedInvocation)
                    ? prefetchedCall
                    : await _toolPipeline.PrepareAsync(
                        new ToolCallRequest(invocationContext, ToolCallOrigin.ModelLoop)
                        {
                            RequireApprovalForChanges = request.RequireApprovalForChanges,
                            ChangeToolsWithoutApproval = request.ChangeToolsWithoutApproval,
                            Agent = agent,
                            VisibleToolNames = functions.Select(function => function.Name).ToArray(),
                            Approval = approvalDecision,
                            MaxInlineCharacters = contextBudget.MaxToolResponseCharacters,
                            TurnTimeLimit = ToolTimeLimit(agent, toolCall.Name, context.Limits)
                        },
                        cancellationToken);
                var toolDescriptor = prepared.Descriptor;

                if (prepared.Status is ToolCallStatus.NotVisible)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeNotVisible);
                    var hiddenToolEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ToolAuthorizationDenied,
                        prepared.Message!,
                        tenantId) with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            reason = prepared.Reason,
                            isError = true
                        }
                    };
                    hiddenToolEvent = await PublishEventAsync(hiddenToolEvent, context, cancellationToken);
                    yield return hiddenToolEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true);
                    continue;
                }

                if (prepared.Status is ToolCallStatus.InvalidArguments)
                {
                    // The call never runs, but it is a tool call: it is counted and gets an Error span that carries the
                    // fixed error code only, never the arguments or the validation message.
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeInvalidArguments);
                    using (var invalidActivity = LariDiagnostics.StartToolCall(toolCall.Name, toolCall.CallId))
                    {
                        LariDiagnostics.FailToolCall(invalidActivity, ToolErrorCodes.InvalidArguments);
                    }

                    DebugLog(
                        "Tool call rejected by schema validation. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Problem={Problem}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        prepared.Reason);
                    var validationFailedEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ToolCallCompleted,
                        prepared.ErrorCode is null
                            ? $"Tool '{toolCall.Name}' ({toolCall.CallId}) failed schema validation: {prepared.Reason}."
                            : $"Tool '{toolCall.Name}' ({toolCall.CallId}) was refused before approval: {prepared.Message}",
                        tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            isError = true,
                            errorCode = prepared.ErrorCode ?? ToolErrorCodes.InvalidArguments,
                            retryable = false
                        }
                    };
                    validationFailedEvent = await PublishEventAsync(validationFailedEvent, context, cancellationToken);
                    yield return validationFailedEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true);
                    continue;
                }

                if (prepared.Status is ToolCallStatus.Denied)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeDenied);
                    DebugLog(
                        "Tool call denied by authorization. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Reason={Reason}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        prepared.Reason);
                    var deniedEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ToolAuthorizationDenied,
                        prepared.Reason ?? $"Access denied for tool '{toolCall.Name}'.",
                        tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            reason = prepared.Reason
                        }
                    };
                    deniedEvent = await PublishEventAsync(deniedEvent, context, cancellationToken);
                    yield return deniedEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true);
                    continue;
                }

                // The provider's list of callers is not a security boundary: a call made from code runs only for a released tool.
                if (prepared.Status is ToolCallStatus.ApprovalRequired or ToolCallStatus.Ready
                    && CodeExecutionConventions.CalledFromCode(messages).Contains(toolCall.CallId)
                    && !(toolDescriptor is not null && CodeExecutionConventions.MayBeCalledFromCode(toolDescriptor)))
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeInvalidArguments);
                    var codeCallText = $"Not run: '{toolCall.Name}' cannot be called from code. Call it directly.";
                    var codeCallEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) was not run: it is not released to calls from code.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor?.Annotation,
                            isError = true,
                            errorCode = ToolErrorCodes.InvalidArguments,
                            reason = "code_call_not_allowed",
                            retryable = false
                        }
                    };
                    codeCallEvent = await PublishEventAsync(codeCallEvent, context, cancellationToken);
                    yield return codeCallEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, codeCallText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, codeCallText, isError: true);
                    continue;
                }

                if (toolDescriptor is { IsPaid: true }
                    && prepared.Status is ToolCallStatus.ApprovalRequired or ToolCallStatus.Ready
                    && _runtimeLimits.MaxPaidToolCallsPerRun is { } maxPaidCalls
                    && rootBudget.PaidToolCalls >= maxPaidCalls)
                {
                    // Refused before anyone is asked to approve it, and before it can spend: the model reads the error and
                    // tells the user, who can start a new request for more.
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeLimited);
                    // The call is refused and counted; the run goes on.
                    LariDiagnostics.RecordRunCapped(agent.Name, "paid_tool_calls");
                    var paidLimitText = $"Not run: this request already made {maxPaidCalls} paid tool call(s), which is the limit. Tell the user what was generated and that more needs a new request.";
                    var paidLimitEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) was not run: paid tool call limit ({maxPaidCalls}) reached.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments),
                            isError = true,
                            errorCode = ToolErrorCodes.Limited,
                            reason = "paid_tool_call_limit",
                            limit = maxPaidCalls,
                            retryable = false
                        }
                    };
                    paidLimitEvent = await PublishEventAsync(paidLimitEvent, context, cancellationToken);
                    yield return paidLimitEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, paidLimitText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, paidLimitText, isError: true);
                    continue;
                }

                if (prepared.Status is ToolCallStatus.ApprovalRequired or ToolCallStatus.Ready
                    && agent.FindToolLimit(toolCall.Name)?.MaxCalls is { } maxToolUses
                    && callsByTool.GetValueOrDefault(toolCall.Name) >= maxToolUses)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeLimited);
                    var toolLimitText = $"Not run: '{toolCall.Name}' may be called {maxToolUses} time(s) in one run of this agent. Continue without it.";
                    var toolLimitEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) was not run: the agent's limit for this tool ({maxToolUses}) was reached.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor?.Annotation,
                            isError = true,
                            errorCode = ToolErrorCodes.Limited,
                            reason = "agent_tool_call_limit",
                            limit = maxToolUses,
                            retryable = false
                        }
                    };
                    toolLimitEvent = await PublishEventAsync(toolLimitEvent, context, cancellationToken);
                    yield return toolLimitEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, toolLimitText));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, toolLimitText, isError: true);
                    continue;
                }

                // A background tool never pauses the run and never runs inside it: the call is recorded as a durable action
                // (waiting for approval when the tool needs it) and the model gets the action id back at once. A decision already
                // taken inline for this call (a run that paused before the tool was switched to background) is honoured as before.
                if (toolDescriptor is { ExecutionMode: ToolExecutionMode.Background }
                    && approvalDecision is null
                    && prepared.Status is ToolCallStatus.ApprovalRequired or ToolCallStatus.Ready)
                {
                    totalToolCalls++;
                    callsByTool[toolCall.Name] = callsByTool.GetValueOrDefault(toolCall.Name) + 1;
                    rootBudget.AddToolCall();
                    if (toolDescriptor.IsPaid)
                    {
                        rootBudget.AddPaidToolCall();
                    }

                    string backgroundReply;
                    var backgroundIsError = false;
                    Lari.AI.Core.BackgroundActions.Domain.BackgroundAction? backgroundAction = null;
                    var backgroundCreated = false;
                    if (_backgroundActions is null)
                    {
                        backgroundReply = $"Tool '{toolCall.Name}' runs in the background, which this host does not support; it was not run.";
                        backgroundIsError = true;
                    }
                    else
                    {
                        try
                        {
                            (backgroundAction, backgroundCreated) = await _backgroundActions.RequestAsync(
                                new Lari.AI.Runtime.BackgroundActions.BackgroundActionRequest(
                                    tenantId,
                                    userId,
                                    agent.Id.Value,
                                    agent.Name,
                                    runId.Value,
                                    context.Request.RootRunId?.Value,
                                    sessionId?.ToString(),
                                    // The id comes from the model: a control character (U+0000) in it would be rejected by a
                                    // PostgreSQL text column, so it is cleaned the same way every time the call is replayed.
                                    SensitiveText.StripControlCharacters(toolCall.CallId) ?? string.Empty,
                                    toolCall.Name,
                                    argumentsJson,
                                    toolDescriptor,
                                    SensitiveText.StripControlCharacters(toolDescriptor.Annotation))
                                {
                                    PermissionCeiling = context.Request.PermissionCeiling,
                                    RequireApprovalForChanges = context.Request.RequireApprovalForChanges
                                },
                                cancellationToken);
                            backgroundReply = _backgroundActions.BuildModelReply(backgroundAction);
                        }
                        catch (Lari.AI.Runtime.BackgroundActions.BackgroundActionRefusedException refused)
                        {
                            backgroundReply = refused.Message;
                            backgroundIsError = true;
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            // A store outage must not fail the whole run: the model gets a tool error and can carry on. The log
                            // carries the exception type and message only, never the arguments.
                            _logger?.LogWarning(
                                "Background action for tool {ToolName} in run {RunId} could not be recorded: {ErrorType}: {ErrorMessage}",
                                toolCall.Name, runId.Value, exception.GetType().Name, SensitiveText.RedactSecrets(exception.Message));
                            backgroundReply = $"Tool '{toolCall.Name}' could not be queued in the background right now; it was not run. Try again later.";
                            backgroundIsError = true;
                        }
                    }

                    if (backgroundAction is not null && backgroundCreated)
                    {
                        var requestedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.BackgroundActionRequested,
                            $"Tool '{toolCall.Name}' ({toolCall.CallId}) was requested as background action {backgroundAction.Id}.", tenantId)
                            with
                        {
                            Data = new
                            {
                                actionId = backgroundAction.Id,
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                status = backgroundAction.Status.ToString(),
                                argumentsSummary = backgroundAction.ArgumentsSummary,
                                risk = toolDescriptor.Risk.ToString(),
                                requiresApproval = backgroundAction.RequiresApproval,
                                annotation = toolDescriptor.Annotation,
                                annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments)
                            }
                        };
                        requestedEvent = await PublishEventAsync(requestedEvent, context, cancellationToken);
                        yield return requestedEvent;
                    }

                    var backgroundCompletedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        backgroundIsError
                            ? $"Tool '{toolCall.Name}' ({toolCall.CallId}) could not be started in the background."
                            : $"Tool '{toolCall.Name}' ({toolCall.CallId}) was recorded as a background action.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments),
                            result = backgroundReply,
                            isError = backgroundIsError,
                            backgroundActionId = backgroundAction?.Id,
                            backgroundStatus = backgroundAction?.Status.ToString()
                        }
                    };
                    backgroundCompletedEvent = await PublishEventAsync(backgroundCompletedEvent, context, cancellationToken);
                    yield return backgroundCompletedEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, backgroundReply));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, backgroundReply, backgroundIsError);
                    continue;
                }

                ToolInvocationResult? result = null;
                Exception? error = null;

                // The approver of this call, if a human approved it. Reported on ToolCallStarted.
                string? approvedBy = null;

                if (prepared.Status is ToolCallStatus.ApprovalRequired)
                {
                    DebugLog(
                        "Tool call is waiting for approval. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Risk={Risk} RequiresApproval={RequiresApproval}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        toolDescriptor!.Risk,
                        toolDescriptor.RequiresApproval);
                    // A run without durable history continues from this transcript after the
                    // decision. It is stored in the checkpoint, because the loop below does not survive the pause.
                    string? approvalTranscriptJson = null;
                    if (!durableHistory)
                    {
                        var capture = await CapturePausedTranscriptAsync(messages, runId, tenantId);
                        if (capture.Failure is not null || capture.Json is null)
                        {
                            if (capture.Failure is not null)
                            {
                                yield return capture.Failure;
                            }

                            yield break;
                        }

                        approvalTranscriptJson = capture.Json;
                    }

                    await SaveCheckpointAsync(
                        runId,
                        BuildCheckpoint(waitingForApprovalCallId: toolCall.CallId, transcriptJson: approvalTranscriptJson) with
                        {
                            ApprovalTermsHash = toolDescriptor.ApprovalRequirement?.TermsHash
                        },
                        cancellationToken);

                    // Make the run state visible before publishing the
                    // event. The UI can render the approval button and a
                    // user can click it immediately; TryDecideToolCallAsync
                    // must already see WaitingForApproval or that first
                    // click would race into a false conflict.
                    await _runStore.UpdateStateAsync(runId, AgentRunState.WaitingForApproval, cancellationToken);

                    var approvalArgumentsJson = JsonSerializer.Serialize(toolCall.Arguments);
                    var changes = await Lari.AI.Core.Tools.Ports.ApprovalChanges.ReadAsync(
                        _approvalChangeSources,
                        new ToolInvocationContext(toolCall.CallId, toolCall.Name, approvalArgumentsJson, runId, tenantId)
                        {
                            UserId = userId,
                            BrandId = request.BrandId,
                            PermissionCeiling = request.PermissionCeiling
                        },
                        cancellationToken);
                    // A tool that hides its arguments hides the preview of what they name too.
                    var shownArguments = ApprovalEventArguments(approvalArgumentsJson, toolDescriptor, out var shownTruncated, out var shownFields);
                    var preview = shownArguments is null
                        ? null
                        : await Lari.AI.Core.Tools.Ports.ApprovalPreviews.ReadAsync(
                            _approvalPreviewSources,
                            new Lari.AI.Core.Tools.Ports.ApprovalPreviewRequest(
                                new ToolInvocationContext(toolCall.CallId, toolCall.Name, approvalArgumentsJson, runId, tenantId)
                                {
                                    UserId = userId,
                                    BrandId = request.BrandId,
                                    PermissionCeiling = request.PermissionCeiling
                                }, userId),
                            cancellationToken);
                    var approvalEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ApprovalRequested,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) requires manual approval.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = shownArguments,
                            argumentsTruncated = shownTruncated,
                            argumentsTruncatedFields = shownFields,
                            argumentsSummary = SensitiveText.SummarizeArguments(approvalArgumentsJson),
                            risk = toolDescriptor.Risk.ToString(),
                            requiresApproval = true,
                            requesterMayApprove = RequesterMayApprove(toolDescriptor, tenantId, context.Request.UserId),
                            fromVoice = context.Request.InputOrigin.IsVoice(),
                            description = toolDescriptor.Description,
                            annotation = toolDescriptor.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments),
                            approvalRequirement = toolDescriptor.ApprovalRequirement,
                            changes,
                            preview,
                            previewUnavailable = preview is null && Lari.AI.Core.Tools.Ports.ApprovalPreviews.Handles(_approvalPreviewSources, toolCall.Name)
                        }
                    };
                    LariDiagnostics.RecordApprovalRequested();
                    approvalEvent = await PublishEventAsync(approvalEvent, context, cancellationToken);
                    yield return approvalEvent;

                    yield break; // End the stream here. Resuming will pick up.
                }

                if (prepared.Status is ToolCallStatus.ApprovalRejected)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeRejected);
                    DebugLog(
                        "Tool call rejected by approval decision. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Reason={Reason}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        prepared.Reason);
                    // A reviewer explicitly rejected this call, so unlike the "no decision yet" case above
                    // it must not ask for approval again. The rejection (and its reason, if any) is the
                    // tool result, so the model can adapt instead of repeating the same call.
                    var rejectedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        prepared.Message!, tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            isError = true,
                            rejected = true,
                            reason = prepared.Reason,
                            decidedBy = prepared.DecidedBy,
                            errorCode = ToolErrorCodes.ApprovalRejected,
                            retryable = false
                        }
                    };
                    rejectedEvent = await PublishEventAsync(rejectedEvent, context, cancellationToken);
                    yield return rejectedEvent;
                    toolResultMessage.Contents.Add(
                        new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true,
                        rejected: true);
                    if (request.ParentRunId is not null)
                    {
                        // A specialist that was told no does not carry on: a model that keeps asking for gated tools would
                        // pause the run again and again. It ends, and the root run ends with this message.
                        haltAfterRound ??= RejectionText(language, agent.Name, toolCall.Name, prepared.Reason, prepared.DecidedBy);
                    }

                    continue;
                }

                if (offersUserQuestions && string.Equals(toolCall.Name, UserQuestionTool.Name, StringComparison.OrdinalIgnoreCase))
                {
                    var refusalCode = ToolErrorCodes.InvalidArguments;
                    string? refusal = null;
                    if (!UserQuestionRules.TryParse(argumentsJson, out var questions, out var problem))
                    {
                        refusal = $"Schema validation failed: {problem}";
                    }
                    else if (_userQuestionGuards.Select(guard => guard.Refuse(questions)).FirstOrDefault(reason => reason is not null) is { } questionBlocked)
                    {
                        refusalCode = ToolErrorCodes.Denied;
                        refusal = $"Not asked: {questionBlocked}";
                    }
                    else if (rootBudget.UserQuestions >= _userQuestions.MaxPerRun)
                    {
                        refusalCode = ToolErrorCodes.Limited;
                        refusal = $"Not asked: this request already asked the user {_userQuestions.MaxPerRun} time(s), which is the limit. Continue with a sensible default, or stop and say what you need.";
                    }

                    if (refusal is not null)
                    {
                        LariDiagnostics.RecordToolInvocation(
                            toolCall.Name,
                            refusalCode == ToolErrorCodes.Limited ? LariDiagnostics.ToolOutcomeLimited : LariDiagnostics.ToolOutcomeInvalidArguments);
                        var refusedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                            $"Tool '{toolCall.Name}' ({toolCall.CallId}) was not run.", tenantId)
                            with
                        {
                            Data = new
                            {
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                result = refusal,
                                isError = true,
                                errorCode = refusalCode,
                                retryable = false
                            }
                        };
                        refusedEvent = await PublishEventAsync(refusedEvent, context, cancellationToken);
                        yield return refusedEvent;
                        toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, refusal));
                        await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, refusal, isError: true);
                        continue;
                    }

                    string? questionTranscriptJson = null;
                    if (!durableHistory)
                    {
                        var capture = await CapturePausedTranscriptAsync(messages, runId, tenantId);
                        if (capture.Failure is not null || capture.Json is null)
                        {
                            if (capture.Failure is not null)
                            {
                                yield return capture.Failure;
                            }

                            yield break;
                        }

                        questionTranscriptJson = capture.Json;
                    }

                    totalToolCalls++;
                    rootBudget.AddToolCall();
                    rootBudget.AddUserQuestion();
                    var pendingQuestion = new PendingUserQuestion(
                        toolCall.CallId,
                        questions,
                        DateTimeOffset.UtcNow.AddMinutes(_userQuestions.TimeoutMinutes));
                    await SaveCheckpointAsync(
                        runId,
                        BuildCheckpoint(transcriptJson: questionTranscriptJson) with { UserQuestion = pendingQuestion },
                        cancellationToken);
                    // Visible before the event, so an answer given at once already finds the run waiting.
                    await _runStore.UpdateStateAsync(runId, AgentRunState.WaitingForInput, cancellationToken);
                    var askedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UserQuestionAsked,
                        "The agent is asking the user a question.", tenantId)
                        with
                    { Data = UserQuestionData(pendingQuestion) };
                    askedEvent = await PublishEventAsync(askedEvent, context, cancellationToken);
                    yield return askedEvent;

                    yield break; // End the stream here. The response resumes the run.
                }

                approvedBy = prepared.Request.Invocation.ApprovedBy;
                invocationContext = prepared.Request.Invocation;

                // ToolCallStarted is published once the call is cleared to run: after the
                // approval gate, so a call waiting for approval has not started.
                var toolStartEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallStarted,
                    $"Starting tool '{toolCall.Name}' ({toolCall.CallId}).", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId = toolCall.CallId,
                        toolName = toolCall.Name,
                        arguments = toolCall.Arguments,
                        annotation = toolDescriptor?.Annotation,
                        annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                        approvedBy
                    }
                };
                toolStartEvent = await PublishEventAsync(toolStartEvent, context, cancellationToken);
                yield return toolStartEvent;

                using var toolActivity = LariDiagnostics.StartToolCall(toolCall.Name, toolCall.CallId);

                totalToolCalls++;
                callsByTool[toolCall.Name] = callsByTool.GetValueOrDefault(toolCall.Name) + 1;
                rootBudget.AddToolCall();
                if (toolDescriptor is { IsPaid: true })
                {
                    rootBudget.AddPaidToolCall();
                }

                DebugLog(
                    "Tool invocation starting. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Timeout={Timeout}",
                    runId.Value,
                    agent.Name,
                    toolCall.Name,
                    toolCall.CallId,
                    ToolTimeLimit(agent, toolCall.Name, context.Limits));

                // The pipeline bounds each individual call (default 60s) and reports a failure instead of throwing.
                var toolStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var toolCallResult = prefetchedInvocation is not null
                    ? await prefetchedInvocation
                    : await _toolPipeline.InvokeAsync(prepared, cancellationToken);
                if (toolCallResult.Status is ToolCallStatus.Completed or ToolCallStatus.Limited)
                {
                    // A refused (limited) call is an error result the model can read, not a missing answer.
                    result = toolCallResult.Result;
                    if (toolCallResult.Status == ToolCallStatus.Limited)
                    {
                        // A call that did not run does not use up the run's tool-call budget.
                        totalToolCalls--;
                        callsByTool[toolCall.Name]--;
                        rootBudget.RemoveToolCall();
                    }
                }
                else
                {
                    error = toolCallResult.Error;
                }

                // What the call cost: its own reported cost plus the model calls it made (a vision call). It counts toward the
                // cost ceiling here, once, and each model call is its own usage event, as the automatic image description is.
                if (toolCallResult.Result.CostUsd is { } toolCostUsd)
                {
                    rootBudget.AddCost(toolCostUsd);
                }

                foreach (var modelCall in toolCallResult.Result.ModelCalls ?? [])
                {
                    var callTokens = modelCall.Usage ?? new TokenUsage(0, 0);
                    var callMessage = $"Tool '{toolCall.Name}' ({toolCall.CallId}) made a {modelCall.Purpose} call | Model: {modelCall.Provider}/{modelCall.ModelId}"
                        + (modelCall.Usage is null ? " | Usage not reported" : $" | Input: {callTokens.InputTokens} | Output: {callTokens.OutputTokens}")
                        + (modelCall.CostUsd is { } callCost ? $" | Est. Cost: {callCost:F6} USD" : string.Empty)
                        + (modelCall.DurationMs is { } callDuration ? $" | {callDuration} ms" : string.Empty);
                    var modelCallEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UsageRecorded, callMessage, tenantId) with
                    {
                        Data = new LariUsageRecorded(callTokens, modelCall.CostUsd, "USD")
                    };
                    yield return await PublishEventAsync(modelCallEvent, context, CancellationToken.None);
                }

                foreach (var generation in toolCallResult.Result.Generations ?? [])
                {
                    var generationMessage = $"Tool '{toolCall.Name}' ({toolCall.CallId}) generated {generation.Kind} | Model: {generation.Provider}/{generation.ModelId}"
                        + (generation.Cost is { } generationCost
                            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" | Est. Cost: {generationCost:F6} {generation.Currency}")
                            : " | No price known");
                    var generationEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.GenerationRecorded, generationMessage, tenantId) with
                    {
                        Data = new LariGenerationRecorded(generation.Kind, generation.Provider, generation.ModelId, generation.Cost, generation.Currency)
                    };
                    yield return await PublishEventAsync(generationEvent, context, CancellationToken.None);
                }

                LariDiagnostics.RecordToolInvocation(
                    toolCall.Name,
                    toolCallResult.Status == ToolCallStatus.Limited
                        ? LariDiagnostics.ToolOutcomeLimited
                        : error is not null || result?.IsError == true
                            ? LariDiagnostics.ToolOutcomeError
                            : LariDiagnostics.ToolOutcomeOk,
                    System.Diagnostics.Stopwatch.GetElapsedTime(toolStarted));

                if (error != null)
                {
                    LariDiagnostics.FailToolCall(toolActivity, toolCallResult.Result.ErrorCode ?? ToolErrorCodes.ToolFailed);
                    ToolFailureLog(
                        error,
                        "Tool invocation failed. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId);
                    // The pipeline's text, not the exception's: for a timeout the exception only says that something was cancelled.
                    var failureText = toolCallResult.Result.Response + repeatNote;
                    var failureReason = failureText.StartsWith("Error: ", StringComparison.Ordinal) ? failureText["Error: ".Length..] : failureText;
                    var toolFailedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) failed: {failureReason}", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            error = failureReason,
                            isError = true,
                            errorCode = toolCallResult.Result.ErrorCode ?? ToolErrorCodes.ToolFailed,
                            retryable = toolCallResult.Result.IsRetryable
                        }
                    };
                    toolFailedEvent = await PublishEventAsync(toolFailedEvent, context, cancellationToken);
                    yield return toolFailedEvent;

                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, failureText));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        failureText,
                        isError: true);
                }
                else if (result != null)
                {
                    DebugLog(
                        "Tool invocation returned. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} IsError={IsError} ResponseCharacters={ResponseCharacters} TotalToolCalls={TotalToolCalls}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        result.IsError,
                        result.Response?.Length ?? 0,
                        totalToolCalls);

                    var toolResponse = await _placeholderSubstitution.SubstituteAsync(
                        result.Response, untrustedPlaceholderContext, cancellationToken) + repeatNote;

                    var toolCompletedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) completed.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            result = toolResponse,
                            isError = result.IsError,
                            errorCode = result.ErrorCode,
                            retryable = result.IsRetryable
                        }
                    };
                    toolCompletedEvent = await PublishEventAsync(toolCompletedEvent, context, cancellationToken);
                    yield return toolCompletedEvent;

                    if (!result.IsError
                        && await CreateCitationEventAsync(runId, seq, tenantId, toolCall.CallId, toolCall.Name, result.Response, retrievedSources) is { } citedEvent)
                    {
                        yield return await PublishEventAsync(citedEvent, context, cancellationToken);
                    }

                    if (!result.IsError && toolCallResult.Status == ToolCallStatus.Completed)
                    {
                        successfulCalls[toolCall.Name] = successfulCalls.GetValueOrDefault(toolCall.Name) + 1;
                        if (toolDescriptor is { } doneTool && (doneTool.Risk != ToolRisk.ReadOnly || doneTool.EffectiveRequiresApproval || doneTool.IsPaid))
                        {
                            dataChangingCalls.Add($"{toolCall.Name} ({toolCall.CallId})");
                            repeatedCalls.Reset();
                        }
                    }

                    if (!result.IsError)
                    {
                        var skillEvent = await CreateSkillEventAsync(
                            runId,
                            seq,
                            agent,
                            tenantId,
                            toolCall.Name,
                            toolCall.Arguments,
                            toolResponse,
                            cancellationToken);
                        if (skillEvent is not null)
                        {
                            skillEvent = await PublishEventAsync(skillEvent, context, cancellationToken);
                            yield return skillEvent;
                        }
                    }

                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, toolResponse));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        toolResponse,
                        result.IsError);
                }
            }

            // Recorded on a tool result, which is stored with the turn: every later request offers the tools at this point.
            if (skillToolCatalog is not null
                && toolResultMessage.Contents.OfType<FunctionResultContent>().LastOrDefault() is { } offering)
            {
                var activeNow = await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId?.ToString(), cancellationToken, offersUserQuestions, !request.AllowsUserQuestions, request.BrandId);
                var added = activeNow.Select(function => function.Name)
                    .Where(name => skillToolCatalog.Any(declared => declared.Name == name)
                        && !functions.Any(function => function.Name == name))
                    .ToArray();
                if (added.Length > 0)
                {
                    (offering.AdditionalProperties ??= [])[ThinkingReplay.ToolAdditionsKey] = added;
                }
            }

            messages.Add(toolResultMessage);
            taskTokensSpent += tokenLedger.CountTokens([toolResultMessage]);

            // Save Tool Result Message
            if (sessionId.HasValue && _messageStore != null)
            {
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Tool, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    AIContents = toolResultMessage.Contents.ToList(),
                    RunId = runId.Value
                }, CancellationToken.None);
            }

            // The complete tool round is now represented in the durable
            // conversation. Clearing the checkpoint prevents a later resume
            // or reconciliation pass from replaying an already committed
            // round.
            await _runStore.SetToolCallCheckpointAsync(
                runId,
                null,
                cancellationToken);

            if (haltAfterRound is not null)
            {
                var haltDelta = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, haltAfterRound, tenantId)
                    with
                { Data = haltAfterRound };
                haltDelta = await PublishEventAsync(haltDelta, context, cancellationToken);
                yield return haltDelta;
                var haltMessage = new ChatMessage(ChatRole.Assistant, haltAfterRound);
                messages.Add(haltMessage);
                if (sessionId.HasValue && _messageStore != null)
                {
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = haltAfterRound,
                        AIContents = haltMessage.Contents.ToList(),
                        RunId = runId.Value
                    }, CancellationToken.None);
                }

                // A delegated run ends as cancelled, with the reason the parent looks for. The root run completes with the
                // message as its final answer.
                var haltEnd = request.ParentRunId is not null
                    ? await FinishAsync(
                        runId,
                        tenantId,
                        AgentRunState.Cancelled,
                        AgentRunEventType.RunCancelled,
                        $"Run of agent '{agent.Name}' stopped: a reviewer rejected a tool call.",
                        "Approval rejected",
                        data: new { reason = ApprovalRejectedReason, output = haltAfterRound })
                    : await FinishAsync(
                        runId,
                        tenantId,
                        AgentRunState.Completed,
                        AgentRunEventType.RunCompleted,
                        $"Run completed for agent '{agent.Name}'.",
                        data: RunCompletedData(haltAfterRound));
                if (haltEnd is not null)
                {
                    yield return haltEnd;
                }

                yield break;
            }

            // A read_skill call in this tool round may have activated a skill
            // (see SkillTools.ReadSkill / ISkillActivationStore) — re-resolve
            // the function list so its AllowedTools are available on the next
            // model request. Gated on SkillBindings.Count so an agent with no
            // catalog skills pays no extra registry lookups per turn.
            if (agent.SkillBindings.Count > 0)
            {
                // The prefix a provider signs reasoning against includes the tool list, so the tools already offered keep
                // their position and a skill's new tools are appended at the end.
                var toolsBeforeActivation = functions.Count;
                functions = AppendOnlyTools(functions, await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId?.ToString(), cancellationToken, offersUserQuestions, !request.AllowsUserQuestions, request.BrandId));
                // Any change of the tool list, an appended tool too, fails the prefix check of a thinking block signed before it, so the
                // signed payloads are cleared here instead of being refused by the API and resent (the client sends this round without thinking).
                // Withheld tools offered by a message leave the list, and so the signed reasoning, as it was.
                var toolListChanged = skillToolCatalog is null
                    ? functions.Count != toolsBeforeActivation
                    : ThinkingReplay.Fingerprint(systemPrompt, requestTools)
                        != ThinkingReplay.Fingerprint(systemPrompt, DeferredToolList(functions, skillToolCatalog, messages));
                if (toolListChanged) ThinkingReplay.Reset(messages);
                // A newly activated skill can add several tool schemas. Recompute the message
                // budget before the next model turn; otherwise the old first-turn budget leaves
                // the provider to account for the extra schemas without any context headroom.
                estimatedToolSchemaTokens = ContextBudgetManager.EstimateToolTokens(
                    functions,
                    contextBudget.CharactersPerToken);
                messageInputTokenBudget = Math.Max(
                    128,
                    contextBudget.InputTokenBudget - estimatedToolSchemaTokens);
                delegateFunctionsByName = functions
                    .OfType<DelegateAIFunction>()
                    .ToDictionary(function => function.Name, StringComparer.Ordinal);
                chatOptions.Tools = functions.Count > 0 ? functions.Cast<AITool>().ToList() : null;
            }

            loopCount++;
            rootBudget.AddIteration();
            if (limitReason is null && loopCount >= maxIterations)
            {
                TripLimit("iteration_limit", LimitNotice(language, RuntimeNoticeCodes.IterationLimit, $"Run stopped: iteration limit ({maxIterations}) reached.", maxIterations), maxIterations);
            }

            if (CheckTreeLimits() && !closing)
            {
                // The next model call is the closing one: no tool can be used, and the model is asked to say what was done.
                closing = true;
                chatOptions.ToolMode = ChatToolMode.None;
                ThinkingReplay.Reset(messages);
                messages.Add(new ChatMessage(ChatRole.User, ClosingInstruction(limitMessage!, successfulCalls, dataChangingCalls)));
            }

            DebugLog(
                "Tool round completed. RunId={RunId} Agent={AgentName} NextIteration={NextIteration} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                runId.Value,
                agent.Name,
                loopCount + 1,
                totalToolCalls,
                totalDelegations);

            var modelRequestEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ModelRequestStarted,
                $"Reiterating with tool results (Iteration {loopCount + 1}).", tenantId);
            modelRequestEvent = await PublishEventAsync(modelRequestEvent, context, cancellationToken);
            yield return modelRequestEvent;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            DebugLog(
                "Execution loop completed. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                runId.Value,
                agent.Name,
                loopCount,
                totalToolCalls,
                totalDelegations);
            // The loop leaves through a break when the model stops asking for tools, and the count grows only at
            // the end of a tool round, so a count at the limit means the model still wanted tools and was stopped.
            AgentRunEvent? completedEvent;
            LariDiagnostics.RecordRunLoop(agent.Name, loopCount, totalToolCalls);
            if (closing)
            {
                var closingText = finalOutput;
                if (string.IsNullOrWhiteSpace(closingText))
                {
                    // The closing call gave no text (it failed, or answered with a tool call it may not make): the runtime
                    // writes the summary itself, so the user is never left with an empty reply.
                    closingText = LimitFallbackText(language, limitMessage!, successfulCalls, dataChangingCalls);
                    var fallbackDelta = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, closingText, tenantId)
                        with
                    { Data = closingText };
                    fallbackDelta = await PublishEventAsync(fallbackDelta, context, cancellationToken);
                    yield return fallbackDelta;
                    var fallbackMessage = new ChatMessage(ChatRole.Assistant, closingText);
                    messages.Add(fallbackMessage);
                    if (sessionId.HasValue && _messageStore != null)
                    {
                        await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                        {
                            TenantId = tenantId,
                            Content = closingText,
                            AIContents = fallbackMessage.Contents.ToList(),
                            RunId = runId.Value
                        }, CancellationToken.None);
                    }
                }

                var cappedBy = CappedBy(limitReason ?? "iteration_limit");
                LariDiagnostics.RecordRunCapped(agent.Name, cappedBy);
                completedEvent = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Capped,
                    AgentRunEventType.RunFailed,
                    limitMessage!,
                    limitReason switch
                    {
                        "iteration_limit" => "MaxIterations reached",
                        "tool_call_limit" => "MaxToolCalls reached",
                        "repeated_tool_call" => "Repeated tool call",
                        _ => limitMessage!
                    },
                    data: new
                    {
                        reason = limitReason,
                        cappedBy,
                        limit = limitValue,
                        output = closingText,
                        recordedWrites = dataChangingCalls,
                        iterations = loopCount,
                        toolCalls = totalToolCalls
                    },
                    finishReason: finishReason);
            }
            else
            {
                // The budget is advice to the model, so a run that used it up still ends with its own answer.
                var budgetExhausted = agent.TaskBudgetTokens is { } budget && taskTokensSpent >= budget;
                if (budgetExhausted)
                {
                    LariDiagnostics.RecordRunCapped(agent.Name, "task_budget");
                }

                ObserveReplyLanguage(replyLanguage, finalOutput, runId, agent.Name);
                completedEvent = await FinishAsync(
                    runId,
                    tenantId,
                    budgetExhausted ? AgentRunState.Capped : AgentRunState.Completed,
                    AgentRunEventType.RunCompleted,
                    $"Run completed for agent '{agent.Name}'.",
                    data: RunCompletedData(finalOutput, finishReason,
                        await RetrievedByRunAsync(tenantId, runId, retrievedSources, resumed, cancellationToken),
                        new RunLoopUsage(loopCount, totalToolCalls, budgetExhausted ? "task_budget" : null)),
                    finishReason: finishReason);
            }

            if (completedEvent is not null)
            {
                // After the run ended, which cleared its checkpoint, and before the parent reads the terminal event.
                if (request.RetainTranscript)
                {
                    await RetainTranscriptAsync(runId, messages, request.ReasoningEffortOverride);
                }

                yield return completedEvent;
            }
        }
        else
        {
            DebugLog(
                "Execution loop cancelled. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                runId.Value,
                agent.Name,
                loopCount,
                totalToolCalls,
                totalDelegations);
            // The supervisor knows why the run stopped (the caller cancelled, or the time limit fired) and ends it.
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // --- Deterministic in-memory loop (for tests and samples without a real model) ---

    /// <summary>
    /// A model can return two calls of one round with the same or a blank id, and a provider whose ids are a hash of the call (Vertex)
    /// returns the same id for an identical call in a later round. A call whose id was already used, in this round or in an earlier one of
    /// the run, would be taken for a completed one and receive the earlier call's stored result without running, so such a call gets an
    /// id of its own. The first use of an id keeps it, so a retry of one response still finds its stored step.
    /// </summary>
    private static List<FunctionCallContent> NormalizeToolCallIds(
        List<FunctionCallContent> calls, int iteration, IReadOnlyCollection<string>? usedInEarlierRounds = null)
    {
        var seen = new HashSet<string>(usedInEarlierRounds ?? [], StringComparer.Ordinal);
        var normalized = new List<FunctionCallContent>(calls.Count);
        for (var index = 0; index < calls.Count; index++)
        {
            var call = calls[index];
            if (string.IsNullOrWhiteSpace(call.CallId) || seen.Contains(call.CallId))
            {
                var candidate = $"call-{iteration}-{index}";
                for (var attempt = 1; seen.Contains(candidate); attempt++)
                {
                    candidate = $"call-{iteration}-{index}-{attempt}";
                }

                call = new FunctionCallContent(candidate, call.Name, call.Arguments);
            }

            seen.Add(call.CallId);
            normalized.Add(call);
        }

        return normalized;
    }

    private static List<string> UsedToolCallIds(IEnumerable<ChatMessage> messages)
        => messages
            .SelectMany(message => message.Contents)
            .OfType<FunctionCallContent>()
            .Select(call => call.CallId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();
}
