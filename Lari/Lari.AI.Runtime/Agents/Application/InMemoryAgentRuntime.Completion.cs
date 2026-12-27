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

// Ending runs, and the context a run is continued and written with.
public sealed partial class InMemoryAgentRuntime
{
    /// <summary>
    /// Ends a run: the one place that writes a terminal state and publishes the terminal event. It never uses a
    /// caller's token, because the cancellation or timeout that ended the run must not stop the end from being
    /// recorded. The state is written before the event, so a subscriber that sees the terminal event can read
    /// the final state at once.
    /// </summary>
    /// <returns>
    /// The terminal event, or <c>null</c> when the run is missing, is already terminal (another path ended it first),
    /// has no legal way to reach a terminal state, or when <paramref name="publish"/> is <c>false</c> and the caller
    /// has already published its own event.
    /// </returns>
    internal async ValueTask<AgentRunEvent?> FinishAsync(
        AgentRunId runId,
        string tenantId,
        AgentRunState finalState,
        AgentRunEventType eventType,
        string message,
        string? errorMessage = null,
        object? data = null,
        bool publish = true,
        string? failureReason = null,
        AgentRunError? error = null,
        string? finishReason = null)
    {
        if (OwnershipOf(runId)?.IsLost == true)
        {
            // The lease was lost: another node may own and be running this run now, so this node ends nothing.
            _logger?.LogWarning("Run {RunId} is not ended here: this node lost its lease.", runId.Value);
            return null;
        }

        var run = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        if (run is null || AgentRunTransitions.IsTerminal(run.State))
        {
            return null;
        }

        if (!AgentRunTransitions.CanTransition(run.State, finalState))
        {
            // A state that cannot be reached from here (for example TimedOut for a run that never started) still
            // has to end the run, so it ends as failed.
            if (!AgentRunTransitions.CanTransition(run.State, AgentRunState.Failed))
            {
                _logger?.LogWarning(
                    "Run {RunId} cannot move from {State} to {FinalState} or to Failed; it was left as it is.",
                    runId.Value,
                    run.State,
                    finalState);
                return null;
            }

            finalState = AgentRunState.Failed;
            eventType = AgentRunEventType.RunFailed;
        }

        var ownership = OwnershipOf(runId);
        if (ownership is { FencingToken: not RunFencing.Unfenced }
            && !await _runStore.HeartbeatAsync(
                runId, DateTimeOffset.UtcNow, ownership.FencingToken, CancellationToken.None))
        {
            // Checked before the run's tool round and checkpoint are touched: a replaced worker leaves all of it alone.
            _logger?.LogWarning("Run {RunId} is not ended here: the run store holds a newer fencing token.", runId.Value);
            ownership.MarkLost();
            return null;
        }

        try
        {
            await PersistInterruptedRoundAsync(run);
        }
        catch (Exception ex)
        {
            // A history write must not prevent the run from ending.
            _logger?.LogWarning(ex, "Could not record the interrupted tool round of run {RunId}.", runId.Value);
        }

        await _runStore.SetToolCallCheckpointAsync(runId, null, CancellationToken.None);
        if (!await TryCompleteRunAsync(runId, finalState, errorMessage))
        {
            return null;
        }

        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, CancellationToken.None);
        LariDiagnostics.RecordRunOutcome(agent?.Name ?? run.AgentId.Value.ToString(), finalState.ToString().ToLowerInvariant());
        if (RunFailureReasons.Classify(finalState, eventType, failureReason, data) is { } reason)
        {
            LariDiagnostics.RunFailuresCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));
        }

        if (!publish)
        {
            return null;
        }

        // The terminal event draws from the run's shared counter too: a background action may have published on the stream meanwhile,
        // from another process when the allocator is shared.
        long terminalSequence;
        if (agent is not null)
        {
            terminalSequence = await (await SeqForAsync(runId, agent, run.TenantId, CancellationToken.None)).NextAsync();
        }
        else
        {
            var terminalCounter = RunSequenceLedger.Default.For(runId);
            terminalCounter.EnsureAtLeast(await _runEventBus.GetLastSequenceAsync(runId, CancellationToken.None));
            terminalSequence = terminalCounter.Next();
        }

        var terminalEvent = CreateEvent(runId, terminalSequence, eventType, message, run.TenantId) with
        {
            Data = data,
            FinishReason = finishReason,
            Error = eventType == AgentRunEventType.RunFailed ? error ?? RunFailureReasons.ErrorOf(data) : null
        };
        if (eventType == AgentRunEventType.BudgetExceeded)
        {
            LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
        }

        try
        {
            return agent is null
                ? await PublishWithoutContextAsync(terminalEvent)
                : await PublishEventAsync(terminalEvent, CreateStoredRunContext(run, agent), CancellationToken.None);
        }
        catch (RunLeaseLostException)
        {
            // The bus refused the terminal event: another node owns the run, and this one ends nothing.
            return null;
        }
    }

    /// <summary>
    /// A run that ends inside a tool round has stored the assistant message with its calls but not the results.
    /// Stores one tool message with a result for every call of the round, so the session never holds an
    /// unanswered call.
    /// </summary>
    private async ValueTask PersistInterruptedRoundAsync(AgentRun run)
    {
        var checkpoint = run.ToolCallCheckpoint;
        if (checkpoint is not { Calls.Count: > 0 }
            || checkpoint.CliPauseCount is not null
            || _messageStore is null
            || !Guid.TryParse(run.SessionId, out var sessionId))
        {
            return;
        }

        var completed = checkpoint.CompletedCalls
            .GroupBy(result => result.CallId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Response, StringComparer.Ordinal);
        var contents = checkpoint.Calls
            .Select(call => (AIContent)new FunctionResultContent(
                call.CallId,
                completed.TryGetValue(call.CallId, out var response) ? response : ToolPairSanitizer.InterruptedResult))
            .ToList();
        await _messageStore.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Tool, DateTimeOffset.UtcNow)
            {
                TenantId = run.TenantId,
                AIContents = contents,
                RunId = run.Id.Value
            },
            CancellationToken.None);
    }

    private async ValueTask<AgentRunEvent> PublishWithoutContextAsync(AgentRunEvent runEvent)
    {
        await PublishFencedAsync(runEvent, CancellationToken.None);
        return runEvent;
    }

    /// <summary>
    /// Publishes an event of a run this node processes under a lease. The event carries the lease's fencing token
    /// (<see cref="RunOwnership.FencingToken"/>); a bus that holds a higher token for the run refuses it, and the refusal
    /// stops this worker: the ownership is marked lost, which cancels the processing loop, and
    /// <see cref="RunLeaseLostException"/> is thrown. Nothing is published then. A run without a fenced ownership (no
    /// lease, a lock service that issues no tokens, a delegated child run) is published as it always was.
    /// </summary>
    /// <summary>
    /// The ownership this call runs under: the one the orchestrator driving it set for its processing, when it is for this
    /// run, and otherwise the registry's.
    /// </summary>
    private RunOwnership? OwnershipOf(AgentRunId runId)
    {
        var current = RunOwnership.Current;
        return current is not null && current.Is(runId) ? current : _runOwnerships.For(runId);
    }

    private async ValueTask PublishFencedAsync(AgentRunEvent runEvent, CancellationToken cancellationToken)
    {
        var ownership = OwnershipOf(runEvent.RunId);
        if (ownership is null || ownership.FencingToken == RunFencing.Unfenced)
        {
            await _runEventBus.PublishAsync(runEvent, cancellationToken);
            await NotifyWebhooksAsync(runEvent);
            return;
        }

        if (ownership.IsLost
            || !await _runEventBus.PublishAsync(runEvent, ownership.FencingToken, cancellationToken))
        {
            _logger?.LogWarning(
                "Run {RunId} event {EventType} was not published: this node no longer owns the run (fencing token {FencingToken}).",
                runEvent.RunId.Value,
                runEvent.Type,
                ownership.FencingToken);
            ownership.MarkLost();
            throw new RunLeaseLostException(runEvent.RunId);
        }

        await NotifyWebhooksAsync(runEvent);
    }

    // Queued only after the bus accepted the event, so a node that lost the run's lease never announces it. It never throws.
    private ValueTask NotifyWebhooksAsync(AgentRunEvent runEvent)
        => _webhookPublisher is null ? ValueTask.CompletedTask : _webhookPublisher.PublishAsync(runEvent, CancellationToken.None);

    /// <summary>
    /// Ends the run in the store on behalf of this node's lease. <c>false</c> when the store refused it because a
    /// higher fencing token is recorded, in which case the ownership is marked lost and the run was left as it is.
    /// </summary>
    private async ValueTask<bool> TryCompleteRunAsync(AgentRunId runId, AgentRunState finalState, string? errorMessage)
    {
        var ownership = OwnershipOf(runId);
        var completion = new RunCompletion(runId, finalState, DateTimeOffset.UtcNow, errorMessage)
        {
            FencingToken = ownership?.FencingToken ?? RunFencing.Unfenced
        };
        if (await _runStore.CompleteAsync(completion, completion.FencingToken, CancellationToken.None))
        {
            return true;
        }

        _logger?.LogWarning(
            "Run {RunId} was not ended as {FinalState}: this node no longer owns the run (fencing token {FencingToken}).",
            runId.Value,
            finalState,
            completion.FencingToken);
        ownership?.MarkLost();
        return false;
    }

    /// <summary>
    /// The context a stored run is published under when no model loop is running for it: the agent,
    /// the request the run was started with, and its delegation correlation.
    /// </summary>
    private AgentExecutionContext CreateStoredRunContext(AgentRun run, AgentDefinition agent)
        => new(
            agent,
            WithDelegationCorrelation(
                new AgentRunRequest(agent.Id, run.Input) { VersionId = run.VersionId, SessionId = run.SessionId, UserId = run.UserId, TenantId = run.TenantId, PermissionCeiling = run.PermissionCeiling, RequireApprovalForChanges = run.RequireApprovalForChanges, InputOrigin = run.InputOrigin },
                run),
            run.Id,
            _runtimeLimits);

    /// <summary>
    /// The arguments an approval request carries for the person who decides: redacted and bounded (see <see cref="ApprovalArguments"/>),
    /// or null when the tool hides its arguments or they are not an object. The request event is only read by callers of the run.
    /// </summary>
    // The same two rules the approval itself enforces, so a card does not offer a button that answers 409.
    private bool RequesterMayApprove(ToolDescriptor? descriptor, string? tenantId, string? requester)
        => descriptor?.Risk != ToolRisk.Privileged && !_toolApprovals.RefusesApprover(tenantId, requester, requester);

    private static JsonObject? ApprovalEventArguments(string? argumentsJson, ToolDescriptor? descriptor, out bool truncated, out IReadOnlyList<string> truncatedFields)
    {
        truncated = false;
        truncatedFields = [];
        if (descriptor is null || descriptor.HideApprovalArguments || ApprovalArguments.Redact(argumentsJson) is not { } shown)
        {
            return null;
        }

        truncated = shown.Truncated;
        truncatedFields = shown.TruncatedFields;
        return shown.Value;
    }

    /// <summary>Repeats the approval request of a run that is still waiting for its decision.</summary>
    private async IAsyncEnumerable<AgentRunEvent> RepeatApprovalRequestAsync(
        AgentRun run,
        ToolCallCheckpoint checkpoint,
        string pendingCallId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");
        var context = CreateStoredRunContext(run, agent);
        var pending = checkpoint.Calls.FirstOrDefault(call => call.CallId == pendingCallId);
        var toolName = pending?.ToolName ?? string.Empty;
        var cliSummary = checkpoint.CliApprovalId is { } cliId
            ? (await FindCliApprovalAsync(run.TenantId, run.UserId, cliId, cancellationToken))?.Summary
            : null;

        var repeatedDescriptor = pending is null || checkpoint.CliApprovalId is not null
            ? null
            : await ResolveToolDescriptorAsync(agent, toolName, run.TenantId, cancellationToken);
        var requirement = repeatedDescriptor?.ApprovalRequirement;

        // The approver must see what will run, so the saved arguments travel with the repeated request.
        var seq = await SeqForAsync(run.Id, agent, run.TenantId, cancellationToken);
        var approvalEvent = CreateEvent(run.Id, await seq.NextAsync(), AgentRunEventType.ApprovalRequested,
            $"Tool '{toolName}' ({pendingCallId}) requires manual approval.", run.TenantId)
            with
        {
            Data = pending is null
                ? (object)new { toolCallId = pendingCallId, toolName, fromVoice = run.InputOrigin.IsVoice() }
                : checkpoint.CliApprovalId is not null
                    ? new { toolCallId = pendingCallId, toolName, summary = cliSummary, requiresApproval = true, fromVoice = run.InputOrigin.IsVoice() }
                    : new
                    {
                        fromVoice = run.InputOrigin.IsVoice(),
                        requesterMayApprove = RequesterMayApprove(repeatedDescriptor, run.TenantId, run.UserId),
                        toolCallId = pendingCallId,
                        toolName,
                        arguments = ApprovalEventArguments(pending.ArgumentsJson, repeatedDescriptor, out var shownTruncated, out var shownFields),
                        argumentsTruncated = shownTruncated,
                        argumentsTruncatedFields = shownFields,
                        argumentsSummary = SensitiveText.SummarizeArguments(pending.ArgumentsJson),
                        approvalRequirement = requirement
                    }
        };
        approvalEvent = await PublishEventAsync(approvalEvent, context, cancellationToken);
        yield return approvalEvent;
    }

    /// <summary>
    /// Continues a paused run from its checkpoint: loads the agent with the settings the run
    /// started with, emits the resume event, optionally records the delegation result for the
    /// paused call, and runs the model loop to its next pause or terminal state.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ContinueRunAsync(
        AgentRun run,
        ToolCallCheckpoint? checkpoint,
        string resumeReason,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var runId = run.Id;
        _runChannels.Carry(runId.Value, run.Channel);
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        if (agent == null) throw new InvalidOperationException("Agent not found.");
        if (!agent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is disabled.");
        }
        if (!string.IsNullOrWhiteSpace(agent.TenantId)
            && !string.Equals(agent.TenantId, run.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is not available in tenant '{run.TenantId}'.");
        }

        // Prefer settings captured when the run started. The fallback keeps
        // runs created before these fields existed resumable.
        var storedChatClientName = agent.ChatClientName;
        agent = agent with
        {
            ChatClientName = string.IsNullOrWhiteSpace(run.ResolvedChatClientName)
                ? agent.ChatClientName
                : run.ResolvedChatClientName,
            ModelId = string.IsNullOrWhiteSpace(run.ResolvedModelId)
                ? agent.ModelId
                : run.ResolvedModelId
        };
        agent = DropProviderOptionsOfOtherProvider(agent, storedChatClientName);

        var request = new AgentRunRequest(agent.Id, run.Input)
        {
            VersionId = run.VersionId,
            SessionId = run.SessionId,
            UserId = run.UserId,
            TenantId = run.TenantId,
            ExecutionMode = run.ExecutionMode,
            ChatClientNameOverride = run.ResolvedChatClientName,
            ModelIdOverride = run.ResolvedModelId,
            AllowsUserQuestions = run.AllowsUserQuestions,
            TemperatureOverride = run.TemperatureOverride,
            BatchProcessing = run.BatchProcessing,
            PermissionCeiling = run.PermissionCeiling,
            RequireApprovalForChanges = run.RequireApprovalForChanges,
            InputOrigin = run.InputOrigin,
            ModelContext = run.ModelContext
        };

        request = WithDelegationCorrelation(request, run);

        request = await WithRootConversationAsync(request, run, cancellationToken);

        var context = new AgentExecutionContext(agent, request, runId, _runtimeLimits);

        // The caller has already claimed the run (paused to Running), so the run is observable
        // as Running before AgentStarted is emitted, even when another node picks up the continuation.

        // Seed from the durable event log rather than starting at 0, so
        // replay ordering for subscribers survives a resume (possibly on a
        // different instance) instead of colliding with sequence numbers
        // already delivered before the pause.
        var seq = await SeqForAsync(runId, agent, run.TenantId, cancellationToken);
        var tenantId = run.TenantId;

        var resumedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.AgentStarted, resumeReason, tenantId);
        resumedEvent = await PublishEventAsync(resumedEvent, context, cancellationToken);
        yield return resumedEvent;

        var resumedResolution = await _chatClientProvider.ResolveClientAsync(
            agent.ChatClientName, tenantId, AgentProviderOptions.ForModel(agent.ProviderOptions, agent.ModelId), cancellationToken);
        var chatClient = resumedResolution.Client
            ?? throw new InvalidOperationException(
                $"Chat client '{agent.ChatClientName}' is not registered.");

        using var resumedActivity = LariDiagnostics.StartResumedAgentRun(
            agent.Name,
            runId.Value.ToString(),
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId));
        if (await CreateProviderOptionsEventAsync(runId, seq, tenantId, agent, resumedResolution, resumedActivity) is { } resumedOptionsEvent)
        {
            resumedOptionsEvent = await PublishEventAsync(resumedOptionsEvent, context, cancellationToken);
            yield return resumedOptionsEvent;
        }

        // A resumed child run keeps reading the session it descends from, so its lines carry that session id.
        var resumedScope = RunLogScope.CreateState(
            runId.Value,
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId),
            tenantId,
            run.UserId,
            run.AgentId.Value);
        await foreach (var evt in RunLogScope.Wrap(_logger, resumedScope, LariDiagnostics.WithCurrentActivity(resumedActivity, RunModelLoopAsync(
            chatClient,
            context,
            runId,
            seq,
            tenantId,
            run.UserId,
            resumePendingToolCalls: true,
            resumeCheckpoint: checkpoint,
            cancellationToken: cancellationToken))))
        {
            yield return evt;
        }

        // RunModelLoopAsync owns terminal completion. In particular, a resumed
        // round can request a second approval; never overwrite that state with
        // Completed merely because the async iterator yielded control.
        var currentRun = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        if (currentRun?.State == AgentRunState.Running)
        {
            await TryCompleteRunAsync(runId, AgentRunState.Completed, errorMessage: null);
        }
    }

    /// <summary>
    /// A delegated child that is resumed or cancelled keeps the correlation it was started with, so
    /// its events stay attached to the delegation tree of the root run. The correlation is read from the stored
    /// run, so any node can resume or cancel the child.
    /// </summary>
    /// <summary>
    /// The agent's provider settings belong to the provider the agent stores. A run that uses another one (a caller override,
    /// a child inheriting its parent's provider) must not apply them: they were validated against a different module.
    /// </summary>
    /// <summary>
    /// The tokens a conversation has used against its token budget: the session total, with the cache reads of each model counted at that
    /// model's own weight (cache-read price over input price in the price list) instead of the configured default, which stays the
    /// weight of a model without a price or without a cache-read price.
    /// </summary>
    private async ValueTask<int> SessionProcessedTokensAsync(ChatSession session)
    {
        var total = (long)session.TotalUsage.TotalProcessedTokens;
        if (_pricingService is null)
        {
            return (int)Math.Min(int.MaxValue, total);
        }

        foreach (var model in session.ModelUsage.Values)
        {
            var cacheRead = model.Tokens.CacheReadTokens ?? 0;
            if (cacheRead <= 0)
            {
                continue;
            }

            var weight = TokenBudgetWeights.WeightFor(await _pricingService.GetPricingAsync(model.Provider, model.ModelId, CancellationToken.None));
            if (weight is not null)
            {
                total += TokenBudgetWeights.WeightedCacheRead(cacheRead, weight) - TokenBudgetWeights.WeightedCacheRead(cacheRead);
            }
        }

        return (int)Math.Clamp(total, 0, int.MaxValue);
    }

    /// <summary>
    /// The payload of a usage event: the tokens and cost of the call plus the weight its cache reads count with against a token budget
    /// (the model's own weight, the configured default when its price list has none) and the budget tokens that result.
    /// </summary>
    private static LariUsageRecorded UsageRecordedData(TokenUsage tokens, decimal? cost, string currency, ModelPricing? pricing)
    {
        var weight = (tokens.CacheReadTokens ?? 0) > 0 ? TokenBudgetWeights.WeightFor(pricing) ?? TokenBudgetWeights.CacheReadWeight : (decimal?)null;
        return new LariUsageRecorded(tokens, cost, currency, weight, tokens.ProcessedTokens(weight));
    }

    private static AgentDefinition DropProviderOptionsOfOtherProvider(AgentDefinition agent, string storedChatClientName)
        => agent.ProviderOptions is { Count: > 0 }
            && !string.Equals(agent.ChatClientName, storedChatClientName, StringComparison.OrdinalIgnoreCase)
                ? agent with { ProviderOptions = null }
                : agent;

    /// <summary>
    /// Shows a run which provider settings of its agent took effect and which were ignored: the effective non-secret values on
    /// the run span (tag and one event per ignored setting) and one <see cref="AgentRunEventType.ModelRequestStarted"/> event
    /// that carries them in its data. Null, and nothing recorded, for an agent without provider options.
    /// </summary>
    private async ValueTask<AgentRunEvent?> CreateProviderOptionsEventAsync(
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        AgentDefinition agent,
        ChatClientResolution resolution,
        System.Diagnostics.Activity? activity)
    {
        if (!resolution.HasOptionDetails)
        {
            return null;
        }

        var applied = resolution.AppliedOptions ?? new Dictionary<string, string>();
        var ignored = resolution.IgnoredOptions ?? [];
        var description = AgentProviderOptions.Describe(applied);
        if (description.Length > 0)
        {
            activity?.SetTag("lari.provider.options", description);
        }

        foreach (var issue in ignored)
        {
            activity?.AddEvent(new System.Diagnostics.ActivityEvent(
                "lari.provider.option.ignored",
                tags: new System.Diagnostics.ActivityTagsCollection
                {
                    ["provider"] = agent.ChatClientName,
                    ["option"] = issue.Key,
                    ["reason"] = issue.Kind.ToString(),
                }));
            _logger?.LogWarning(
                "Agent provider setting ignored. RunId={RunId} Agent={AgentName} Provider={Provider} Setting={Setting} Reason={Reason}",
                runId.Value,
                agent.Name,
                agent.ChatClientName,
                issue.Key,
                issue.Kind.ToString());
        }

        var message = description.Length > 0
            ? $"Provider settings for this agent: {description}."
            : "Provider settings for this agent were not applied.";
        var providerOptionsEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ModelRequestStarted, message, tenantId);
        return providerOptionsEvent with
        {
            Data = new
            {
                reason = "provider_options",
                providerOptions = new SortedDictionary<string, string>(new Dictionary<string, string>(applied), StringComparer.Ordinal),
                ignored = ignored.Select(issue => new { option = issue.Key, reason = issue.Kind.ToString() }).ToArray(),
            }
        };
    }

    /// <summary>
    /// A delegated child has no session of its own; a continued one still belongs to the conversation of its root run, where it
    /// reads files and where what it starts is delivered. Only a root run of the same person counts.
    /// </summary>
    private async ValueTask<AgentRunRequest> WithRootConversationAsync(AgentRunRequest request, AgentRun run, CancellationToken cancellationToken)
    {
        if (run.RootRunId is not { } rootRunId || !string.IsNullOrEmpty(run.SessionId))
        {
            return request;
        }

        var rootRun = await _runStore.GetAsync(rootRunId, run.TenantId, cancellationToken);
        return rootRun is { SessionId: { Length: > 0 } rootSession }
            && string.Equals(rootRun.UserId, run.UserId, StringComparison.Ordinal)
                ? request with { WorkspaceSessionId = rootSession }
                : request;
    }

    private static AgentRunRequest WithDelegationCorrelation(AgentRunRequest request, AgentRun run)
        => run.ParentRunId is null
            ? request
            : request with
            {
                RootRunId = run.RootRunId,
                ParentRunId = run.ParentRunId,
                DelegationDepth = run.DelegationDepth,
                DelegationChain = run.DelegationChain,
                ParentChatClientName = run.ParentChatClientName,
                ParentModelId = run.ParentModelId
            };

    /// <summary>The ids of the saved long messages named in <paramref name="contents"/> whose file no longer exists (null when none).</summary>
    private async Task<IReadOnlySet<string>?> FindExpiredLargeInputsAsync(
        IEnumerable<string?> contents,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (_largeInputStore is null) return null;
        HashSet<string>? expired = null;
        var checkedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in contents)
        {
            foreach (var fileId in LargeInputNotice.FileIds(content))
            {
                if (!checkedIds.Add(fileId)) continue;
                if (!await _largeInputStore.ExistsAsync(fileId, tenantId, userId, sessionId, cancellationToken))
                    (expired ??= new HashSet<string>(StringComparer.Ordinal)).Add(fileId);
            }
        }

        return expired;
    }

    /// <summary>The metadata that records which delivery the agent of this turn got, so the chat can badge it truthfully.</summary>
    private static Dictionary<string, string> LargeInputMetadata(string deliveredInput)
        => LargeInputNotice.FirstDelivery(deliveredInput) is { } delivery
            ? new Dictionary<string, string> { [LargeInputNotice.DeliveryMetadataKey] = delivery.ToString() }
            : new Dictionary<string, string>();

    internal const string SpokenReplyInstruction =
        "[Spoken message] The person spoke the next message and will listen to your answer. Start with a short answer of at most "
        + "three plain sentences that makes sense when read aloud, without tables, code or links. Add detail after it only when it is "
        + "needed; the whole reply stays written in the conversation. This applies only to the answer to the next message.";

    // Kept with the message so every screen knows it was spoken, not only the one that recorded it.
    private static Dictionary<string, string> WithVoiceMetadata(Dictionary<string, string> metadata, AgentRunRequest request)
    {
        if (request.InputOrigin.IsVoice())
        {
            metadata[ChatMessageKinds.InputOriginKey] = ((int)request.InputOrigin).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (request.VoiceAudioId is { } audioId)
            {
                metadata[ChatMessageKinds.VoiceAudioIdKey] = audioId;
            }
        }

        return metadata;
    }

    private static Dictionary<string, string> UserInputMetadata(
        string input, IReadOnlyList<MediaReference> references, LargeInputDelivery? inlined)
    {
        var metadata = LargeInputMetadata(input);
        if (inlined is { } delivery)
        {
            metadata[LargeInputNotice.DeliveryMetadataKey] = delivery.ToString();
        }

        if (references.Count > 0)
        {
            var parts = references.Select(reference => new MediaPart(reference.MediaId, reference.Kind switch
            {
                MediaReference.ImageKind => MediaPartKind.Image,
                MediaReference.VideoKind => MediaPartKind.Video,
                MediaReference.AudioKind => MediaPartKind.Audio,
                _ => MediaPartKind.File
            }, reference.ContentType, reference.SizeBytes, reference.ExpiresAt)
            {
                Width = reference.Width,
                Height = reference.Height
            }).ToArray();
            metadata[ChatMessageKinds.MediaPartsKey] = MediaPart.Serialize(parts);
        }
        return metadata;
    }
    /// <summary>The time context block, on the calendar of the tenant's zone (UTC when it has none or it cannot be read).</summary>
    private async Task<string> TimeContextBlockAsync(AgentTimeContext mode, string tenantId, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var zoneId = "UTC";
        if (_systemSettings is not null)
        {
            try
            {
                var settings = await _systemSettings.GetAsync(tenantId, cancellationToken);
                now = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(settings.Presentation.TimeZone));
                zoneId = settings.Presentation.TimeZone;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The block says which zone it used, so falling back to UTC does not mislead.
            }
        }

        var moment = now.ToString(
            mode == AgentTimeContext.DateTime ? "yyyy-MM-dd (dddd) HH:mm" : "yyyy-MM-dd (dddd)",
            System.Globalization.CultureInfo.InvariantCulture);
        return $"{ContextBudgetManager.TimeContextMarker}\nSupplied by the system, not written by the user. Now: {moment}, time zone {zoneId}.\n{ContextBudgetManager.TimeContextClosingTag}";
    }

    /// <summary>
    /// The previous user message of the session, read from the history this run already loaded (no extra store call): the last
    /// plain user message, skipping recalled-memory blocks and tool results. Null when the run has no earlier user message.
    /// </summary>
    private async ValueTask<string?> TurnFactsBlockAsync(
        ITurnFactsProvider provider, string tenantId, string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        try
        {
            var facts = await provider.GetFactsAsync(tenantId, userId, cancellationToken);
            return string.IsNullOrWhiteSpace(facts)
                ? null
                : $"{ContextBudgetManager.TurnFactsMarker}\nSupplied by the system, not written by the user.\n{facts}\n{ContextBudgetManager.TurnFactsClosingTag}";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A run is not failed because a lookup failed.
            _logger?.LogWarning("Turn facts could not be read: {ExceptionType}.", exception.GetType().Name);
            return null;
        }
    }

    internal static string? PreviousUserInput(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Role != ChatRole.User
                || message.Contents.Any(content => content is FunctionResultContent))
            {
                continue;
            }

            var text = message.Text;
            if (string.IsNullOrWhiteSpace(text)
                || text.StartsWith(ContextBudgetManager.MemoryContextMarker, StringComparison.Ordinal)
                || text.StartsWith(ContextBudgetManager.TimeContextMarker, StringComparison.Ordinal)
                || text.StartsWith(ContextBudgetManager.TurnFactsMarker, StringComparison.Ordinal))
            {
                continue;
            }

            return LargeInputNotice.PlainText(text);
        }

        return null;
    }

    private async ValueTask AddRecallMemoryFunctionAsync(
        List<AIFunction> functions, AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        if (_memoryContextInjector is { RecallsAsToolResult: true }
            && await _memoryContextInjector.IsAutoRecallEnabledAsync(tenantId, agent.Id, cancellationToken))
        {
            functions.Add(new RecallMemoryFunction());
        }
    }

    /// <summary>
    /// Adds the recalled block as a <c>recall_memory</c> call and its result, and stores both with the turn. Both carry the
    /// recalled-memory kind, ids and agent scope, so history loading keeps or drops them together.
    /// </summary>
    private async ValueTask AddRecallToolRoundAsync(
        List<ChatMessage> messages,
        ChatMessage block,
        string tenantId,
        Guid? sessionId,
        AgentRunId runId,
        CancellationToken cancellationToken)
    {
        var callId = "recall_" + Guid.NewGuid().ToString("N");
        var call = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, RecallMemoryFunction.FunctionName, new Dictionary<string, object?>())])
        {
            AdditionalProperties = block.AdditionalProperties
        };
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, block.Text)])
        {
            AdditionalProperties = block.AdditionalProperties
        };
        messages.Add(call);
        messages.Add(result);
        if (!sessionId.HasValue || _messageStore is null)
        {
            return;
        }

        foreach (var message in new[] { call, result })
        {
            await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, message.Role, DateTimeOffset.UtcNow)
            {
                TenantId = tenantId,
                AIContents = message.Contents.ToList(),
                Metadata = RecalledMemoryMetadata(block),
                RunId = runId.Value
            }, cancellationToken);
        }
    }

    /// <summary>The metadata of a stored recalled-memory block: its kind and the ids of the memories it was built from.</summary>
    private static Dictionary<string, string> RecalledMemoryMetadata(ChatMessage memoryMessage)
    {
        var metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RecalledMemory };
        if (memoryMessage.AdditionalProperties?.TryGetValue(ChatMessageKinds.MemoryIdsKey, out var ids) == true
            && ids is string idsJson)
        {
            metadata[ChatMessageKinds.MemoryIdsKey] = idsJson;
        }

        if (memoryMessage.AdditionalProperties?.TryGetValue(ChatMessageKinds.MemoryScopeKey, out var scope) == true
            && scope is string agentScope)
        {
            metadata[ChatMessageKinds.MemoryScopeKey] = agentScope;
        }

        return metadata;
    }

    /// <summary>
    /// A stored recalled-memory block is resent only while every memory it came from still exists. The answer per memory id is
    /// kept for the one history load, so a block repeated over many turns costs one lookup per memory.
    /// </summary>
    private async Task<bool> IsRecalledMemoryStillRecallableAsync(
        ChatMessageRecord block,
        string tenantId,
        Dictionary<string, bool> answers,
        CancellationToken cancellationToken)
    {
        if (_memoryContextInjector is null)
        {
            return true;
        }

        foreach (var memoryId in ChatMessageKinds.MemoryIds(block))
        {
            if (!answers.TryGetValue(memoryId, out var recallable))
            {
                recallable = await _memoryContextInjector.AreStillRecallableAsync(tenantId, [memoryId], cancellationToken);
                answers[memoryId] = recallable;
            }

            if (!recallable)
            {
                return false;
            }
        }

        return true;
    }
}
