using Lari.AI.Core.Identity.Domain;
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

// The loop of a run: what is checked and loaded before the model is called, and how the run ends.
public sealed partial class InMemoryAgentRuntime
{
    private async IAsyncEnumerable<AgentRunEvent> RunCoreAsync(
        AgentRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        CliResumeState? cliResume = null,
        (CancellationTokenSource Source, long StartedAt)? durationLimit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var agent = await _agentRegistry.GetAsync(request.AgentId, request.TenantId, AgentDraftVersions.PinOf(request.VersionId), cancellationToken);
        if (agent is null)
        {
            throw new InvalidOperationException($"Agent '{request.AgentId.Value}' not found in registry.");
        }
        if (!agent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is disabled.");
        }
        if (!AgentChannels.Serves(agent, request.Channel))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' does not serve the '{request.Channel}' channel.");
        }
        if (!string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase)
            && !_executionBackends.ContainsKey(agent.ExecutionKind))
        {
            throw new LariException(LariErrorCategory.InvalidRequest,
                $"Agent execution backend '{agent.ExecutionKind}' is not available.");
        }
        if (!string.IsNullOrWhiteSpace(agent.TenantId)
            && !string.Equals(agent.TenantId, request.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is not available in tenant '{request.TenantId}'.");
        }

        var originalChatClientName = agent.ChatClientName;

        // The DefaultAgent that does not pin a provider follows the providers the tenant has configured: the first usable
        // module of DefaultAgent:ProviderPreference serves the run. The choice is stored on the run (ResolvedChatClientName),
        // so a resume, a continuation and every delegated child reuse it instead of resolving again.
        DefaultAgentProviderResolution? automaticProvider = null;
        var automaticProviderUnavailable = false;
        if (_defaultAgentProviderResolver is not null
            && agent.Kind == AgentKind.BuiltInDefaultOrchestrator
            && string.IsNullOrWhiteSpace(agent.ChatClientName)
            && string.IsNullOrWhiteSpace(request.ChatClientNameOverride)
            && request.ParentRunId is null
            && request.ExecutionMode != AgentRunExecutionMode.Deterministic
            && string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
        {
            automaticProvider = await _defaultAgentProviderResolver.ResolveAsync(request.TenantId, cancellationToken);
            if (automaticProvider is null)
            {
                automaticProviderUnavailable = true;
            }
            else
            {
                agent = agent with
                {
                    ChatClientName = automaticProvider.Provider,
                    ModelId = string.IsNullOrWhiteSpace(agent.ModelId) ? automaticProvider.Model : agent.ModelId
                };
                agent = DropProviderOptionsOfOtherProvider(agent, originalChatClientName);
            }
        }

        // A module agent seeded without a provider takes its parent's when it is delegated to. Called directly it has no parent, so
        // on a host with no default chat client it takes what the DefaultAgent runs on: the pinned pair, or the first usable provider.
        // With neither, it is left as it is and fails as before.
        if (agent.Kind == AgentKind.Module
            && string.IsNullOrWhiteSpace(agent.ChatClientName)
            && string.IsNullOrWhiteSpace(request.ChatClientNameOverride)
            && request.ParentRunId is null
            && request.ExecutionMode != AgentRunExecutionMode.Deterministic
            && string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase)
            && _chatClientProvider.GetClient() is null)
        {
            var orchestrator = (await _agentRegistry.ListAsync(request.TenantId, cancellationToken))
                .FirstOrDefault(candidate => candidate.Kind == AgentKind.BuiltInDefaultOrchestrator);
            var provider = orchestrator?.ChatClientName;
            var model = orchestrator?.ModelId;
            if (string.IsNullOrWhiteSpace(provider) && _defaultAgentProviderResolver is not null)
            {
                automaticProvider = await _defaultAgentProviderResolver.ResolveAsync(request.TenantId, cancellationToken);
                provider = automaticProvider?.Provider;
                model = automaticProvider?.Model;
            }

            if (!string.IsNullOrWhiteSpace(provider))
            {
                agent = agent with
                {
                    ChatClientName = provider,
                    ModelId = string.IsNullOrWhiteSpace(agent.ModelId) ? model ?? agent.ModelId : agent.ModelId
                };
                agent = DropProviderOptionsOfOtherProvider(agent, originalChatClientName);
            }
        }

        // A top-level caller may select the tenant-aware provider/model without
        // mutating the seeded definition. Delegated children still inherit the
        // resolved values from their parent when they leave them empty.
        if (!string.IsNullOrWhiteSpace(request.ChatClientNameOverride)
            || !string.IsNullOrWhiteSpace(request.ModelIdOverride))
        {
            agent = agent with
            {
                ChatClientName = string.IsNullOrWhiteSpace(request.ChatClientNameOverride)
                    ? agent.ChatClientName
                    : request.ChatClientNameOverride,
                ModelId = string.IsNullOrWhiteSpace(request.ModelIdOverride)
                    ? agent.ModelId
                    : request.ModelIdOverride
            };
            agent = DropProviderOptionsOfOtherProvider(agent, originalChatClientName);
        }
        else if (request.ParentRunId is not null)
        {
            // Module-seeded specialist agents do not pin a provider/model. A
            // delegated child must still use the same configured model pipeline
            // as its parent; otherwise tenant-aware providers return no client
            // for the empty provider name and the child silently falls back to
            // the deterministic Echo loop.
            agent = agent with
            {
                ChatClientName = string.IsNullOrWhiteSpace(agent.ChatClientName)
                    ? request.ParentChatClientName ?? agent.ChatClientName
                    : agent.ChatClientName,
                ModelId = string.IsNullOrWhiteSpace(agent.ModelId)
                    ? request.ParentModelId ?? agent.ModelId
                    : agent.ModelId
            };
            agent = DropProviderOptionsOfOtherProvider(agent, originalChatClientName);
        }

        if (request.ReasoningEffortOverride is { } effortOverride)
        {
            agent = agent with { ReasoningEffort = effortOverride };
        }

        var runId = request.RunId.HasValue ? new AgentRunId(request.RunId.Value) : AgentRunId.Create();
        var tenantId = request.TenantId;

        DebugLog(
            "Agent execution starting. RunId={RunId} AgentId={AgentId} Agent={AgentName} Tenant={TenantId} ParentRunId={ParentRunId} RootRunId={RootRunId} DelegationDepth={DelegationDepth} Provider={Provider} Model={Model} InputCharacters={InputCharacters}",
            runId.Value,
            agent.Id.Value,
            agent.Name,
            tenantId,
            request.ParentRunId?.Value,
            request.RootRunId?.Value,
            request.DelegationDepth,
            agent.ChatClientName,
            agent.ModelId,
            request.Input.Length);

        LariDiagnostics.DelegationDepthHistogram.Record(Math.Clamp(request.DelegationDepth, 0, 64));
        // Before anything of this run stores or reads the input. A CLI run that continues after an approval was checked when it began.
        var blockedInput = Array.Empty<string>();
        if (cliResume is null)
        {
            (request, blockedInput) = await GuardInputAsync(request, agent, runId, cancellationToken);
        }

        var limits = await ResolveRunLimitsAsync(agent, request.TenantId, cancellationToken);
        if (durationLimit is { } duration)
        {
            ArmDurationLimit(duration.Source, limits.MaxExecutionDuration, _clock.GetElapsedTime(duration.StartedAt));
        }

        var context = new AgentExecutionContext(agent, request, runId, limits);
        Guid? backendSessionId = null;
        if (!string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(request.SessionId))
        {
            if (!Guid.TryParse(request.SessionId, out var parsedSessionId) || _sessionStore is null || _messageStore is null)
                throw new LariException(LariErrorCategory.InvalidRequest, "A valid accessible chat session is required.");
            var session = await _sessionStore.GetAsync(parsedSessionId, tenantId, cancellationToken);
            if (session is null || (!string.IsNullOrEmpty(session.UserId)
                && !string.Equals(session.UserId, request.UserId, StringComparison.Ordinal)))
                throw new LariException(LariErrorCategory.Unauthorized, "The chat session is unavailable.");
            backendSessionId = parsedSessionId;
        }
        else if (!string.IsNullOrWhiteSpace(request.SessionId)
            && _sessionStore is not null
            && Guid.TryParse(request.SessionId, out var modelSessionId))
        {
            var ownedSession = await _sessionStore.GetAsync(modelSessionId, tenantId, cancellationToken);
            if (ownedSession is not null && !string.IsNullOrEmpty(ownedSession.UserId)
                && !string.Equals(ownedSession.UserId, request.UserId, StringComparison.Ordinal))
                throw new LariException(LariErrorCategory.Unauthorized, "The chat session is unavailable.");
        }
        // Usually 0 for a brand-new run, but seeding from the durable event
        // log keeps this correct if RunAsync is ever invoked again for a run
        // id that already has events (e.g. a Created/Queued run picked up
        // after a restart).
        var seq = await SeqForAsync(runId, agent, tenantId, cancellationToken);

        // Validate budget before starting
        if (_budgetService != null && !string.IsNullOrEmpty(tenantId))
        {
            var budgetStatus = await _budgetService.GetStatusAsync(
                tenantId,
                request.UserId,
                agent.Id.Value.ToString(),
                cancellationToken);

            if (budgetStatus.IsAlert)
            {
                var alertEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.BudgetAlert,
                    $"Budget alert for {budgetStatus.Budget.LimitType}: usage is at {budgetStatus.UsagePercentage:P0} of the {budgetStatus.Budget.EffectiveTotalLimit} limit.",
                    tenantId);
                alertEvent = await PublishEventAsync(alertEvent, context, cancellationToken);
                LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeAlert);
                yield return alertEvent;
            }

            if (budgetStatus.IsExceeded)
            {
                var budgetEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.BudgetExceeded,
                    $"Budget exceeded for {budgetStatus.Budget.LimitType}. Limit: {budgetStatus.Budget.EffectiveTotalLimit}, Current: {budgetStatus.CurrentUsage}. Scope: {BudgetService.ScopeName(budgetStatus.Budget)}",
                    tenantId);
                budgetEvent = await PublishEventAsync(budgetEvent, context, cancellationToken);
                LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
                yield return budgetEvent;
                var budgetFailure = new LariException(LariErrorCategory.BudgetExceeded, budgetEvent.Message);
                budgetFailure.Data[BudgetEventPublishedKey] = true;
                throw budgetFailure;
            }
        }

        if (_runSpendGate is not null && !string.IsNullOrEmpty(tenantId) && !string.IsNullOrWhiteSpace(request.BrandId)
            && await _runSpendGate.RefusalAsync(tenantId, request.BrandId, cancellationToken) is { } refusal)
        {
            var refusedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.BudgetExceeded, refusal, tenantId);
            refusedEvent = await PublishEventAsync(refusedEvent, context, cancellationToken);
            LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
            yield return refusedEvent;
            var refused = new LariException(LariErrorCategory.BudgetExceeded, refusedEvent.Message);
            refused.Data[BudgetEventPublishedKey] = true;
            throw refused;
        }

        var existingRun = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (cliResume is null && existingRun != null && existingRun.State is not (AgentRunState.Created or AgentRunState.Queued))
        {
            throw new RunNotStartableException($"Cannot run agent: current state {existingRun.State} cannot be started.");
        }

        // A run the API created as a shell carries the ceiling of its caller: a start or continuation can only narrow it.
        request = request with
        {
            PermissionCeiling = PermissionCeilings.Narrow(request.PermissionCeiling, existingRun?.PermissionCeiling),
            RequireApprovalForChanges = request.RequireApprovalForChanges || existingRun is { RequireApprovalForChanges: true },
            // A run accepted from audio stays so.
            InputOrigin = existingRun is not null && existingRun.InputOrigin.IsVoice() ? existingRun.InputOrigin : request.InputOrigin,
            VoiceAudioId = request.VoiceAudioId ?? existingRun?.VoiceAudioId,
            ModelContext = request.ModelContext ?? existingRun?.ModelContext
        };
        var channel = await ChannelOfRunAsync(request, runId.Value, cancellationToken);
        context = context with { Request = request };

        // An external CLI changes things with its own tools, which the runtime cannot hold for approval.
        if (request.RequireApprovalForChanges
            && !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
        {
            throw new LariException(LariErrorCategory.InvalidRequest,
                $"Agent '{agent.Name}' cannot run here: every change of this run needs approval, which the '{agent.ExecutionKind}' backend cannot ask for.");
        }

        var run = new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Created, request.Input, tenantId, DateTimeOffset.UtcNow)
        {
            // The name and the preview are written once, here (a run the API created as a shell already carries them): the run history
            // shows them after the agent is deleted and searches the preview. A delegated child carries its own agent's name.
            AgentName = RunLabels.ClipAgentName(agent.Name),
            InputPreview = RunLabels.InputPreviewOf(LargeInputNotice.PlainText(request.InputPreviewSource ?? request.Input)),
            SessionId = request.SessionId,
            UserId = request.UserId,
            BrandId = request.BrandId,
            PermissionCeiling = request.PermissionCeiling,
            ExecutionMode = request.ExecutionMode,
            ResolvedChatClientName = agent.ChatClientName,
            ResolvedModelId = agent.ModelId,
            ParentRunId = request.ParentRunId,
            RootRunId = request.RootRunId,
            DelegationDepth = request.DelegationDepth,
            DelegationChain = request.DelegationChain,
            ParentChatClientName = request.ParentChatClientName,
            ParentModelId = request.ParentModelId,
            MediaReferences = request.MediaReferences,
            AllowsUserQuestions = request.AllowsUserQuestions,
            TemperatureOverride = request.TemperatureOverride,
            BatchProcessing = request.BatchProcessing,
            RequireApprovalForChanges = request.RequireApprovalForChanges,
            InputOrigin = request.InputOrigin,
            VoiceAudioId = request.VoiceAudioId,
            ModelContext = request.ModelContext,
            Channel = channel
        };

        if (existingRun == null)
        {
            await _runStore.CreateAsync(run, cancellationToken);
        }

        // The API or another durable caller may create the run shell before the
        // runtime resolves tenant overrides. Refresh the resolved settings
        // before dispatch so an approval continuation uses the same provider,
        // model, and execution mode as the original attempt. A CLI run that continues after an approval was
        // claimed (Running) by the resume and keeps its stored configuration.
        if (cliResume is null)
        {
            await _runStore.SetExecutionConfigurationAsync(
                runId,
                request.ExecutionMode,
                agent.ChatClientName,
                agent.ModelId,
                cancellationToken);
            if (existingRun is not null && !string.IsNullOrWhiteSpace(request.BrandId))
            {
                await _runStore.SetBrandAsync(runId, request.BrandId, cancellationToken);
            }

            await _runStore.UpdateStateAsync(runId, AgentRunState.Queued, cancellationToken);
            await _runStore.UpdateStateAsync(runId, AgentRunState.Running, cancellationToken);
        }

        if (automaticProviderUnavailable)
        {
            const string NoProviderMessage = "No model provider is configured: add a key in Admin > Modules.";
            var noProviderEvent = await FinishAsync(
                runId,
                tenantId,
                AgentRunState.Failed,
                AgentRunEventType.RunFailed,
                NoProviderMessage,
                "provider_not_configured",
                data: new { reason = "provider_not_configured" });
            if (noProviderEvent is not null)
            {
                yield return noProviderEvent;
            }

            yield break;
        }

        var unguardedBackend = blockedInput.Length == 0 && await IsUnguardedBackendAsync(agent, tenantId, cancellationToken);
        if (blockedInput.Length > 0 || unguardedBackend)
        {
            var reason = unguardedBackend ? "guardrail_unsupported_backend" : GuardrailBlockedReason;
            var blockedEvent = await FinishAsync(
                runId,
                tenantId,
                AgentRunState.Failed,
                AgentRunEventType.RunFailed,
                unguardedBackend
                    ? $"Guardrails check the output of this tenant, and they cannot check the '{agent.ExecutionKind}' backend."
                    : $"The message was withheld by a guardrail ({string.Join(", ", blockedInput)}).",
                reason,
                data: new { reason, codes = blockedInput });
            if (blockedEvent is not null)
            {
                yield return blockedEvent;
            }

            yield break;
        }

        if ((agent.MaxIterations ?? _runtimeLimits.MaxIterations) <= 0)
        {
            var zeroIterEvent = await FinishAsync(
                runId,
                tenantId,
                AgentRunState.Completed,
                AgentRunEventType.RunCompleted,
                $"Run completed for agent '{agent.Name}' without tool execution.");
            if (zeroIterEvent is not null)
            {
                yield return zeroIterEvent;
            }

            yield break;
        }

        var startedEvent = cliResume is null
            ? CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.RunStarted, $"Run started for agent '{agent.Name}'.", tenantId) with
            {
                // The message the run answers, so the trace shows what was asked (a long message is clipped; the chat keeps the whole text).
                Data = new
                {
                    input = ClipRunInput(request.Input),
                    inputCharacters = request.Input.Length,
                    inputTruncated = request.Input.Length > MaxRunStartedInputCharacters
                }
            }
            : CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.AgentStarted, "Resuming run after approval.", tenantId);
        startedEvent = await PublishEventAsync(startedEvent, context, cancellationToken);
        yield return startedEvent;

        if (automaticProvider is not null)
        {
            var automaticEvent = CreateEvent(
                runId,
                await seq.NextAsync(),
                AgentRunEventType.ModelRequestStarted,
                string.IsNullOrWhiteSpace(automaticProvider.Model)
                    ? $"Automatic provider: {automaticProvider.DisplayName}."
                    : $"Automatic provider: {automaticProvider.DisplayName} · {automaticProvider.Model}.",
                tenantId) with
            {
                Data = new
                {
                    reason = "automatic_provider",
                    provider = automaticProvider.Provider,
                    model = automaticProvider.Model,
                    considered = automaticProvider.Considered
                        .Select(candidate => new { module = candidate.Module, usable = candidate.Usable, reason = candidate.Reason })
                        .ToArray()
                }
            };
            automaticEvent = await PublishEventAsync(automaticEvent, context, cancellationToken);
            yield return automaticEvent;
        }

        using var activity = LariDiagnostics.StartAgentRun(
            agent.Name,
            runId.Value.ToString(),
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId));
        activity?.SetTag("gen_ai.agent.id", agent.Id.Value.ToString());
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // The supervisor knows why the run stopped (the caller cancelled, or the time limit fired) and ends it.
        cancellationToken.ThrowIfCancellationRequested();

        await _runStore.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None);

        if (!string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
        {
            var backend = _executionBackends[agent.ExecutionKind];
            var output = new System.Text.StringBuilder();
            var retrievedSources = new List<RetrievedCitation>();
            var sessionId = backendSessionId;
            if (sessionId.HasValue)
            {
                // One message more than the window is asked for, to know whether older messages exist.
                var loadedHistory = await _messageStore!.GetHistoryAsync(sessionId.Value, tenantId, ExternalAgentHistoryMessages + 1, cancellationToken);
                var historyHasOlderMessages = loadedHistory.Count > ExternalAgentHistoryMessages;
                var history = historyHasOlderMessages ? loadedHistory.Skip(loadedHistory.Count - ExternalAgentHistoryMessages).ToList() : loadedHistory;
                var completedRuns = new Dictionary<Guid, bool>();
                var authorizedHistory = new List<ChatMessageRecord>();
                foreach (var message in history)
                {
                    // The earlier attempts of this same run (it paused for an approval) are part of the conversation.
                    if (message.RunId is { } previousRunId && previousRunId != runId.Value)
                    {
                        if (!completedRuns.TryGetValue(previousRunId, out var previousCompleted))
                        {
                            var previousRun = await _runStore.GetAsync(new AgentRunId(previousRunId), tenantId, cancellationToken);
                            previousCompleted = previousRun?.State is AgentRunState.Completed or AgentRunState.Capped;
                            completedRuns[previousRunId] = previousCompleted;
                        }
                        if (!previousCompleted) continue;
                    }
                    // A recalled-memory block is for the model loop; an external CLI keeps its own context.
                    if (ChatMessageKinds.IsContextBlock(message)) continue;
                    authorizedHistory.Add(message);
                }

                // The history holds every long message in its canonical form (named for the file tools, which a CLI does not have).
                // An earlier long message is shown to the CLI as its preview, or as expired when the saved file was removed.
                var expiredFiles = await FindExpiredLargeInputsAsync(
                    authorizedHistory.Where(message => message.Role == ChatRole.User).Select(message => message.Content),
                    tenantId, request.UserId ?? string.Empty, sessionId.Value.ToString(), cancellationToken);
                var noStagedFiles = new HashSet<string>(StringComparer.Ordinal);
                for (var index = 0; index < authorizedHistory.Count; index++)
                {
                    var message = authorizedHistory[index];
                    if (message.Role == ChatRole.User && message.Content is { } stored
                        && LargeInputNotice.AdaptForExternal(stored, noStagedFiles, expiredFiles) is var adapted
                        && !ReferenceEquals(adapted, stored))
                    {
                        authorizedHistory[index] = message with { Content = adapted };
                    }
                }

                context = context with { History = authorizedHistory, HistoryHasOlderMessages = historyHasOlderMessages };
            }
            if (sessionId.HasValue && _messageStore is not null)
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    // Stored in the canonical form; this run's CLI got the delivery its profile allows (request.Input).
                    Content = LargeInputNotice.Canonicalize(request.Input),
                    Metadata = WithVoiceMetadata(LargeInputMetadata(request.Input), request),
                    RunId = runId.Value
                }, cancellationToken);

            // Admission: hold the estimated input tokens before any process is spawned, so concurrent attempts
            // cannot together exceed a token budget. The hold is released once the attempt's usage is settled.
            var attemptUsage = new AgentExecutionUsage();
            context = context with { Usage = attemptUsage };
            BudgetReservation? cliHold = null;
            GenerationBudgetReservation? cliUsdHold = null;
            LariException? cliBreach = null;
            if (_budgetService is not null && !string.IsNullOrEmpty(tenantId))
            {
                var estimatedChars = (long)request.Input.Length;
                foreach (var past in context.History) estimatedChars += past.Content?.Length ?? 0;
                try
                {
                    // A hard limit that applies to this caller needs a route that can hold it. A route that only
                    // estimates would let the attempt overshoot, so under the containment policy it is refused
                    // before anything is spawned.
                    if (backend is IBudgetContainmentProbe probe
                        && probe.Assess(context) is { Required: true, Provided: false }
                        && (await _budgetService.GetStatusesAsync(tenantId, cancellationToken)).Any(status =>
                            status.Budget.IsActive
                            && !status.Budget.IsUnlimited
                            && (status.Budget.UserId is null || status.Budget.UserId.Equals(request.UserId, StringComparison.Ordinal))
                            && (status.Budget.AgentId is null || status.Budget.AgentId.Equals(agent.Id.Value.ToString(), StringComparison.Ordinal))))
                    {
                        throw new LariException(LariErrorCategory.BudgetExceeded,
                            "A budget limit applies to this run, but the selected execution route cannot enforce a hard cap.");
                    }

                    // A profile that caps the attempt from the budget gets the headroom before the hold is taken. A budget that
                    // is exactly used up by running attempts leaves nothing to run with, so it is refused here.
                    if (backend is IBudgetContainmentProbe { } capProbe && capProbe.Assess(context).CapFromBudget)
                    {
                        var capUser = string.IsNullOrEmpty(request.UserId) ? null : request.UserId;
                        var capAgent = agent.Id.Value.ToString();
                        var headroom = await _budgetService.GetHeadroomAsync(tenantId, capUser, capAgent, cancellationToken);
                        if (headroom.Tokens is <= 0 || headroom.Usd is <= 0)
                            throw new LariException(LariErrorCategory.BudgetExceeded,
                                "The remaining budget leaves no room for this run, so it was not started.");

                        // The attempt's allowance is itself a hold of the shared store: a concurrent attempt on any replica sees the room
                        // already taken, and the allowance the attempt runs with is the amount granted, not the headroom that was read.
                        var capLimits = capProbe.AllowanceLimits(context);
                        var holdTtl = (capLimits.Timeout > TimeSpan.Zero ? capLimits.Timeout : TimeSpan.FromMinutes(10)) + TimeSpan.FromMinutes(2);
                        long? grantedTokens = null;
                        decimal? grantedUsd = null;
                        if (headroom.Tokens is { } tokenRoom)
                        {
                            var requested = capLimits.MaxTokens > 0 ? Math.Min(tokenRoom, capLimits.MaxTokens) : tokenRoom;
                            cliHold = await _budgetService.ReserveUpToAsync(tenantId, capUser, capAgent, requested, 1, holdTtl, cancellationToken);
                            grantedTokens = cliHold.Tokens;
                        }

                        if (headroom.Usd is { } usdRoom)
                        {
                            var requestedUsd = capLimits.MaxUsd > 0 ? Math.Min(usdRoom, capLimits.MaxUsd) : usdRoom;
                            cliUsdHold = await _budgetService.ReserveUsdUpToAsync(tenantId, capUser, capAgent, requestedUsd, 0.0001m, holdTtl, cancellationToken);
                            grantedUsd = cliUsdHold.Cost;
                        }

                        attemptUsage.SetHeadroom(grantedTokens, grantedUsd);
                    }

                    // A conversation that is already over its per-conversation limit never reaches the CLI.
                    if (sessionId.HasValue && _sessionStore is not null
                        && await _sessionStore.GetAsync(sessionId.Value, tenantId, cancellationToken) is { } cachedForAdmission)
                    {
                        var projected = await SessionProcessedTokensAsync(cachedForAdmission) + cachedForAdmission.EmbeddingTokens
                            + Math.Max(1, estimatedChars / 4);
                        await _budgetService.ValidateConversationUsageAsync(
                            tenantId,
                            string.IsNullOrEmpty(request.UserId) ? null : request.UserId,
                            agent.Id.Value.ToString(),
                            (int)Math.Min(int.MaxValue, projected),
                            cancellationToken);
                    }
                    // With an allowance hold (above) the input is inside it; otherwise the attempt holds an estimate of its input.
                    cliHold ??= await _budgetService.ReserveTokensAsync(
                        tenantId,
                        string.IsNullOrEmpty(request.UserId) ? null : request.UserId,
                        agent.Id.Value.ToString(),
                        Math.Max(1, estimatedChars / 4),
                        cancellationToken);
                }
                catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                {
                    cliBreach = ex;
                }
            }
            if (cliBreach is not null)
            {
                LariDiagnostics.RecordCliAttempt(agent.ExecutionKind, "refused");
                var denied = await FinishAsync(
                    runId, tenantId, AgentRunState.Failed, AgentRunEventType.BudgetExceeded, cliBreach.Message, cliBreach.Message);
                if (denied is not null)
                {
                    yield return denied;
                }

                yield break;
            }

            // Every attempt gets a gateway: it offers the agent's tools and, when the selected profile allows it, delegation (the
            // limit is only known once the route is chosen), and it is how the typed workspace operations are counted and
            // published. With nothing to offer it lists no tools, so no bridge listener is started.
            var toolGateway = new AttemptToolGateway(this, agent, runId, tenantId, request.UserId ?? string.Empty,
                sessionId?.ToString() ?? string.Empty, request.PermissionCeiling, Math.Max(1, _runtimeLimits.MaxToolCalls), attemptUsage, seq);
            context = context with { ToolGateway = toolGateway };
            // An external CLI attempt has no way to wait for an answer, so neither have the agents it delegates to.
            toolGateway.DelegationContext = context with { Request = context.Request with { AllowsUserQuestions = false } };
            toolGateway.RunActivity = activity;

            // Metrics only carry the execution kind and a fixed outcome; ids, prompts and output never become labels.
            var cliStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var cliOutcome = "failed";
            var cliFirstTextSeen = false;
            try
            {
            // The same rule as the model loop: an attempt that can search memory is told to do it before giving up.
            if (await OffersGrantedMemorySearchAsync(agent, toolGateway, tenantId, cancellationToken))
            {
                context = context with
                {
                    Agent = agent with
                    {
                        SystemPrompt = string.IsNullOrWhiteSpace(agent.SystemPrompt)
                            ? MemorySearchInstruction
                            : agent.SystemPrompt + "\n\n" + MemorySearchInstruction
                    }
                };
            }

            // The model loop names the collections in its prompt; without them the first searches only learn that a collection is needed.
            var knowledgeBases = await VisibleKnowledgeBasesAsync(agent, tenantId, request.BrandId, cancellationToken);
            if (knowledgeBases.Count > 0
                && (await toolGateway.ListHostToolsAsync(cancellationToken))
                    .Any(tool => string.Equals(tool.Name, KnowledgeSearchToolName, StringComparison.OrdinalIgnoreCase)))
            {
                var instruction = "Authorized shared knowledge collections: " + string.Join(", ", knowledgeBases)
                    + ". Pass the one that best matches the request as the collection argument of search_knowledge_base.";
                context = context with
                {
                    Agent = context.Agent with
                    {
                        SystemPrompt = string.IsNullOrWhiteSpace(context.Agent.SystemPrompt)
                            ? instruction
                            : context.Agent.SystemPrompt + "\n\n" + instruction
                    }
                };
            }

            // Linked, so that a pending read can be ended when the caller leaves the stream early.
            using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var enumerator = backend.ExecuteAsync(context, attemptCancellation.Token).GetAsyncEnumerator(attemptCancellation.Token);
            Exception? failure = null;
            // One read of the CLI's output is pending at a time. It is started before an event is handed on, so that a
            // delegated child's events can be delivered while the CLI is still waiting for the child.
            var next = enumerator.MoveNextAsync().AsTask();
            try
            {
            while (true)
            {
                if (toolGateway is null) await Task.WhenAny(next);
                else
                {
                    using var waitCancellation = new CancellationTokenSource();
                    var eventArrived = toolGateway.Events.Reader.WaitToReadAsync(waitCancellation.Token).AsTask();
                    await Task.WhenAny(next, eventArrived);
                    await waitCancellation.CancelAsync();
                    // Only this wait is cancelled here; the attempt's own cancellation arrives through the read.
                    try { await eventArrived; } catch (OperationCanceledException) when (waitCancellation.IsCancellationRequested) { }
                }
                await foreach (var bridged in DrainBridgedCallsAsync(toolGateway, runId, seq, tenantId, context, retrievedSources, CancellationToken.None))
                    yield return bridged;
                if (!next.IsCompleted) continue;
                bool hasNext;
                try { hasNext = await next; }
                catch (Exception ex) { failure = ex; break; }
                if (!hasNext) break;
                var text = enumerator.Current;
                next = enumerator.MoveNextAsync().AsTask();
                if (string.IsNullOrEmpty(text)) continue;
                output.Append(text);
                if (!cliFirstTextSeen)
                {
                    cliFirstTextSeen = true;
                    LariDiagnostics.RecordCliFirstText(agent.ExecutionKind,
                        System.Diagnostics.Stopwatch.GetElapsedTime(cliStarted).TotalSeconds);
                }
                var delta = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, text, tenantId)
                    with { Data = text };
                yield return await PublishEventAsync(delta, context, cancellationToken);
            }
            }
            finally
            {
                // Leaving with a read still pending (the caller went away): end it before the enumerator is disposed.
                if (!next.IsCompleted)
                {
                    await attemptCancellation.CancelAsync();
                    try { await next; } catch (Exception) { }
                }
            }

            await foreach (var bridged in DrainBridgedCallsAsync(toolGateway, runId, seq, tenantId, context, retrievedSources, CancellationToken.None))
                yield return bridged;
            toolGateway?.CompleteEvents();

            if (attemptUsage.StagedAttachments is { Count: > 0 } stagedFiles)
            {
                var stagedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.AttachmentsStaged,
                    $"Staged {stagedFiles.Count} attachment(s) for the CLI.", tenantId)
                    with
                {
                    Data = new
                    {
                        files = stagedFiles.Select(file => new
                        {
                            fileId = file.FileId,
                            name = file.Name,
                            path = file.Path,
                            bytes = file.Bytes,
                            sha256 = file.Sha256
                        }).ToArray()
                    }
                };
                yield return await PublishEventAsync(stagedEvent, context, CancellationToken.None);
            }

            // Files the attempt handed back (only a successful attempt has any): recorded for the download routes, then announced.
            if (attemptUsage.ProducedArtifacts.Count > 0 || attemptUsage.SkippedArtifacts.Count > 0)
            {
                var produced = attemptUsage.ProducedArtifacts;
                var skippedFiles = attemptUsage.SkippedArtifacts;
                if (produced.Count > 0 && _artifactStore is not null && !string.IsNullOrEmpty(tenantId))
                {
                    try
                    {
                        var now = DateTimeOffset.UtcNow;
                        await _artifactStore.AddRangeAsync(produced.Select(file => new RunArtifactRecord(
                            tenantId, runId, file.FileId, file.Name, file.Path, file.Bytes, file.Sha256,
                            request.UserId ?? string.Empty, request.SessionId, now)).ToArray(), CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "The artifact records of run {RunId} could not be stored.", runId.Value);
                    }
                }
                var artifactEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ArtifactProduced,
                    produced.Count > 0 ? $"Produced {produced.Count} artifact(s)." : "No artifact was kept.", tenantId)
                    with
                {
                    Data = new
                    {
                        files = produced.Select(file => new
                        {
                            fileId = file.FileId,
                            name = file.Name,
                            workspacePath = file.Path,
                            bytes = file.Bytes,
                            sha256 = file.Sha256
                        }).ToArray(),
                        skipped = skippedFiles.Select(file => new { name = file.Name, reason = file.Reason }).ToArray()
                    }
                };
                yield return await PublishEventAsync(artifactEvent, context, CancellationToken.None);
            }

            // Settlement: the process has ended, so the hold gives way to the measured usage, but only once that usage is on the
            // ledger ("commit first, release after": a budget check on another replica must never see usage that is neither held nor
            // recorded). A failed or cancelled attempt is still charged for whatever it consumed before it stopped. A row that went
            // to the outbox keeps the hold until it lapses (BudgetReleaseMode.KeepUntilExpiry).
            var cliReleaseMode = BudgetReleaseMode.Committed;
            if (attemptUsage.Total is null && attemptUsage.Pause is null
                && _ledgerWriter is not null && !string.IsNullOrEmpty(tenantId))
            {
                // The attempt ran and no usage was measured (nothing was forwarded through the gateway and the CLI printed no
                // figure): the call is still visible on the ledger, with no tokens and no cost, flagged as unavailable.
                var unmeasuredRoute = attemptUsage.Route;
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
                        ModuleName: unmeasuredRoute?.Provider ?? agent.ExecutionKind,
                        Model: unmeasuredRoute?.Model ?? (string.IsNullOrWhiteSpace(agent.ModelId) ? "unknown" : agent.ModelId),
                        Cost: null,
                        Currency: "USD",
                        Timestamp: DateTimeOffset.UtcNow,
                        UsageUnavailable: true,
                        Executor: agent.ExecutionKind,
                        RootRunId: request.RootRunId?.Value.ToString()),
                    CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                {
                    cliReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                }
            }
            if (attemptUsage.Total is null && (cliHold is not null || cliUsdHold is not null))
            {
                if (cliHold is not null) await _budgetService!.ReleaseReservationAsync(cliHold, cliReleaseMode, CancellationToken.None);
                if (cliUsdHold is not null) await _budgetService!.ReleaseGenerationReservationAsync(cliUsdHold, cliReleaseMode, CancellationToken.None);
                cliHold = null;
                cliUsdHold = null;
            }
            if (attemptUsage.Total is { } measured)
            {
                var route = attemptUsage.Route;
                var kindModel = route?.Model ?? (string.IsNullOrWhiteSpace(agent.ModelId) ? "unknown" : agent.ModelId);
                // Price the attempt against the connection's provider and the model it ran, like the model loop
                // does. No price, or no pricing service, leaves the cost unknown rather than zero.
                ModelPricing? cliPricing = route is { } routed && _pricingService is not null
                    ? await _pricingService.GetPricingAsync(routed.Provider, routed.Model, CancellationToken.None)
                    : null;
                decimal? cliCost = cliPricing is null ? null : _costCalculator.Calculate(measured, cliPricing);
                var cliCurrency = cliPricing?.Currency ?? "USD";
                var usageEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UsageRecorded,
                    $"Input: {measured.InputTokens} | Output: {measured.OutputTokens}"
                        + (measured.CacheReadTokens > 0 ? $" | Cache read: {measured.CacheReadTokens}" : "")
                        + (measured.CacheWriteTokens > 0 ? $" | Cache write: {measured.CacheWriteTokens}" : ""),
                    tenantId) with
                {
                    Data = UsageRecordedData(measured, cliCost, cliCurrency, cliPricing)
                };
                if (_ledgerWriter is not null && !string.IsNullOrEmpty(tenantId))
                {
                    if (await _ledgerWriter.WriteWithOutcomeAsync(
                        new EmbeddingUsageRecord(
                            Id: Guid.NewGuid(),
                            TenantId: tenantId,
                            Purpose: EmbeddingUsagePurpose.ChatCompletion,
                            Tokens: measured.TotalTokens,
                            UserId: request.UserId,
                            SessionId: sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(),
                            RunId: runId.Value.ToString(),
                            AgentId: agent.Id.Value.ToString(), AgentName: agent.Name, BrandId: request.BrandId,
                            ModuleName: route?.Provider ?? agent.ExecutionKind,
                            Model: kindModel,
                            Cost: cliCost,
                            Currency: cliCurrency,
                            Timestamp: DateTimeOffset.UtcNow,
                            InputTokens: measured.InputTokens,
                            OutputTokens: measured.OutputTokens,
                            CacheReadTokens: measured.CacheReadTokens,
                            CacheWriteTokens: measured.CacheWriteTokens,
                            IsEstimated: attemptUsage.Estimated,
                            ReasoningTokens: measured.ReasoningTokens,
                            CacheWrite1hTokens: measured.CacheWrite1hTokens,
                            Executor: agent.ExecutionKind,
                            RootRunId: request.RootRunId?.Value.ToString(),
                            PricedModel: cliPricing?.ModelName),
                        CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                    {
                        cliReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                    }
                }
                if (cliHold is not null || cliUsdHold is not null)
                {
                    if (cliHold is not null) await _budgetService!.ReleaseReservationAsync(cliHold, cliReleaseMode, CancellationToken.None);
                    if (cliUsdHold is not null) await _budgetService!.ReleaseGenerationReservationAsync(cliUsdHold, cliReleaseMode, CancellationToken.None);
                    cliHold = null;
                    cliUsdHold = null;
                }
                // Same per-conversation rule as the model loop: the measured usage is added to the session's
                // running total, and a breach ends the run without touching the cache. The ledger above stays
                // the source of truth for what was consumed.
                LariException? conversationBreach = null;
                if (sessionId.HasValue && _sessionStore is not null
                    && await _sessionStore.GetAsync(sessionId.Value, tenantId, CancellationToken.None) is { } cachedSession)
                {
                    if (_budgetService is not null)
                    {
                        try
                        {
                            await _budgetService.ValidateConversationUsageAsync(
                                tenantId,
                                request.UserId,
                                agent.Id.Value.ToString(),
                                await SessionProcessedTokensAsync(cachedSession) + cachedSession.EmbeddingTokens + measured.ProcessedTokens(TokenBudgetWeights.WeightFor(cliPricing)),
                                CancellationToken.None);
                        }
                        catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                        {
                            conversationBreach = ex;
                        }
                    }
                    // A breaching call was paid for like any other. Its usage goes into the totals before the run ends, or the
                    // admission check of a retry would read the old total and pay for the call again.
                    var cliSessionUpdate = UpdateSessionUsageCacheAsync(sessionId.Value, tenantId, route?.Provider ?? agent.ExecutionKind, kindModel, measured, cliCost ?? 0m, cliCurrency);
                    if (conversationBreach is not null)
                        await cliSessionUpdate;
                }
                else if (_sessionStore is not null && ParentSessionOf(request) is { } parentSessionOfCli)
                {
                    // A delegated child has no session of its own: its usage is part of the parent's session.
                    _ = UpdateSessionUsageCacheAsync(parentSessionOfCli, tenantId, route?.Provider ?? agent.ExecutionKind, kindModel, measured, cliCost ?? 0m, cliCurrency);
                }

                yield return await PublishEventAsync(usageEvent, context, CancellationToken.None);

                if (conversationBreach is not null && failure is null)
                {
                    cliOutcome = "budget_exceeded";
                    var exceeded = await FinishAsync(
                        runId,
                        tenantId,
                        AgentRunState.Failed,
                        AgentRunEventType.BudgetExceeded,
                        conversationBreach.Message,
                        conversationBreach.Message);
                    if (exceeded is not null)
                    {
                        yield return exceeded;
                    }

                    yield break;
                }
            }

            if (failure is null or CliAttemptPausedException && attemptUsage.Pause is { } cliPause)
            {
                // The attempt ended because an operation needs a person's approval. The run waits (no terminal event) and
                // continues with a new attempt once the approval is decided.
                cliOutcome = "paused";
                if (sessionId.HasValue && _messageStore is not null)
                    await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                    {
                        TenantId = tenantId,
                        Content = output.Length > 0
                            ? output.ToString()
                            : cliPause.ChildRunId is null
                                ? $"Waiting for approval to {cliPause.Summary}."
                                : $"Waiting to {cliPause.Summary}, which needs an approval.",
                        RunId = runId.Value
                    }, CancellationToken.None);

                var pauses = (cliResume?.PauseCount ?? 0) + 1;
                if (pauses > _maxCliApprovalPauses)
                {
                    if (_cliApprovals is not null)
                        await _cliApprovals.RevokeAsync(cliPause.ApprovalId, tenantId, "run", CancellationToken.None);
                    var tooMany = await FinishAsync(
                        runId, tenantId, AgentRunState.Failed, AgentRunEventType.RunFailed,
                        "The run asked for approval too many times and was stopped.", "too many approval pauses",
                        data: new { reason = "too_many_approval_pauses" });
                    if (tooMany is not null)
                    {
                        yield return tooMany;
                    }

                    yield break;
                }

                if (cliPause.ChildRunId is { } waitingChildRunId)
                {
                    // The run waits for a delegated child that waits for approval (its own approval event is on the child run).
                    // Same order as the model loop: checkpoint, then the visible state, then a look at the child, which may
                    // have finished meanwhile; the parent resumes through the same hand-over as a model run.
                    var delegationCallId = cliPause.DelegationCallId!;
                    await SaveCheckpointAsync(
                        runId,
                        new ToolCallCheckpoint(
                            [new ToolCallCheckpointEntry(delegationCallId, AttemptToolGateway.DelegateToolName, "{}")],
                            [],
                            CreatedAt: DateTimeOffset.UtcNow,
                            WaitingForDelegation: new ToolCallDelegationWait(delegationCallId, waitingChildRunId),
                            CliPauseCount: pauses),
                        CancellationToken.None);
                    await _runStore.UpdateStateAsync(runId, AgentRunState.WaitingForApproval, CancellationToken.None);
                    var child = await _runStore.GetAsync(waitingChildRunId, tenantId, CancellationToken.None);
                    if (child?.State == AgentRunState.WaitingForInput)
                    {
                        await AlignWaitingAncestorsAsync(child);
                    }

                    if (child is not null && AgentRunTransitions.IsTerminal(child.State))
                    {
                        await foreach (var handed in ResumeWaitingParentAsync(
                            runId, waitingChildRunId, child.State, await ReadRunAnswerAsync(waitingChildRunId), tenantId, CancellationToken.None))
                        {
                            yield return handed;
                        }
                    }

                    yield break;
                }

                var approvalCallId = cliPause.ApprovalId.ToString("D");
                await SaveCheckpointAsync(
                    runId,
                    new ToolCallCheckpoint(
                        [new ToolCallCheckpointEntry(approvalCallId, cliPause.ToolName, "{}")],
                        [],
                        WaitingForApprovalCallId: approvalCallId,
                        CreatedAt: DateTimeOffset.UtcNow,
                        CliApprovalId: cliPause.ApprovalId,
                        CliPauseCount: pauses),
                    CancellationToken.None);
                // Visible before the event, as in the model loop: a decision made at once must already see the wait.
                await _runStore.UpdateStateAsync(runId, AgentRunState.WaitingForApproval, CancellationToken.None);
                var pausedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ApprovalRequested,
                    $"Tool '{cliPause.ToolName}' ({approvalCallId}) requires manual approval.", tenantId)
                    with
                {
                    // A summary of the operation only, never its arguments or content.
                    Data = new
                    {
                        toolCallId = approvalCallId,
                        toolName = cliPause.ToolName,
                        summary = cliPause.Summary,
                        risk = (cliPause.ToolName.EndsWith("run_command", StringComparison.Ordinal) ? ToolRisk.Destructive : ToolRisk.Write).ToString(),
                        requiresApproval = true,
                        fromVoice = request.InputOrigin.IsVoice()
                    }
                };
                LariDiagnostics.RecordApprovalRequested();
                yield return await PublishEventAsync(pausedEvent, context, CancellationToken.None);
                yield break;
            }

            if (failure is not null)
            {
                var cancelled = failure is OperationCanceledException && cancellationToken.IsCancellationRequested;
                var capped = failure is LariException { Category: LariErrorCategory.BudgetExceeded };
                var timedOut = failure is CliAttemptTimedOutException;
                cliOutcome = cancelled ? "cancelled" : capped ? "budget_exceeded" : timedOut ? "timed_out" : "failed";
                if (cancelled)
                {
                    // The supervisor knows whether the caller cancelled or the time limit fired, and ends the run.
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }

                if (timedOut)
                    _logger?.LogWarning("CLI attempt timed out. RunId={RunId} Agent={AgentName} Kind={Kind} Tenant={TenantId}", runId.Value, agent.Name, agent.ExecutionKind, tenantId);
                else if (!capped)
                    ErrorLog(failure, "CLI attempt failed. RunId={RunId} Agent={AgentName} Kind={Kind} Tenant={TenantId}", runId.Value, agent.Name, agent.ExecutionKind, tenantId);
                var eventType = capped ? AgentRunEventType.BudgetExceeded : AgentRunEventType.RunFailed;
                var message = capped ? "The attempt reached its token cap and was stopped."
                    : timedOut ? failure.Message : "Agent execution backend failed.";
                var failed = await FinishAsync(
                    runId, tenantId, timedOut ? AgentRunState.TimedOut : AgentRunState.Failed, eventType, message, message,
                    data: timedOut ? new { reason = "timed_out" } : null,
                    error: timedOut ? null : AgentRunError.FromException(failure),
                    finishReason: attemptUsage.FinishReason);
                if (failed is not null)
                {
                    yield return failed;
                }

                yield break;
            }
            if (IsCutOff(attemptUsage.FinishReason) && string.IsNullOrWhiteSpace(output.ToString()))
            {
                var unanswered = await FinishAsync(
                    runId, tenantId, AgentRunState.Failed, AgentRunEventType.RunFailed, OutputLimitMessage,
                    "Model reached its output limit without assistant text.",
                    data: new { reason = OutputLimitReason }, finishReason: attemptUsage.FinishReason);
                if (unanswered is not null)
                {
                    yield return unanswered;
                }

                yield break;
            }
            if (sessionId.HasValue && _messageStore is not null)
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    Content = output.ToString(),
                    RunId = runId.Value
                }, cancellationToken);

            var completed = await FinishAsync(
                runId,
                tenantId,
                AgentRunState.Completed,
                AgentRunEventType.RunCompleted,
                $"Run completed for agent '{agent.Name}'.",
                data: RunCompletedData(output.ToString(), attemptUsage.FinishReason,
                    await RetrievedByRunAsync(tenantId, runId, retrievedSources, cliResume is not null, cancellationToken)),
                finishReason: attemptUsage.FinishReason);
            cliOutcome = "completed";
            if (completed is not null)
            {
                yield return completed;
            }

            yield break;
            }
            finally
            {
                LariDiagnostics.RecordCliAttempt(agent.ExecutionKind, cliOutcome,
                    System.Diagnostics.Stopwatch.GetElapsedTime(cliStarted).TotalSeconds);
                // Safety net for paths that leave before settlement; releasing twice is harmless.
                if (cliHold is not null) await _budgetService!.ReleaseReservationAsync(cliHold, CancellationToken.None);
                if (cliUsdHold is not null) await _budgetService!.ReleaseGenerationReservationAsync(cliUsdHold, CancellationToken.None);
            }
        }

        IChatClient? chatClient;
        ChatClientResolution clientResolution;
        try
        {
            clientResolution = await _chatClientProvider.ResolveClientAsync(
                agent.ChatClientName, tenantId, AgentProviderOptions.ForModel(agent.ProviderOptions, agent.ModelId), cancellationToken);
            chatClient = clientResolution.Client;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            if (exception is Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException notConfigured)
            {
                // An operator's configuration gap, not a defect: one Warning, no stack trace, and "Run failed" does not log it again.
                _logger?.LogWarning(
                    "Run failed: provider not configured. RunId={RunId} TenantHash={TenantHash} Agent={Agent} Provider={Provider} Model={Model} ErrorCode={ErrorCode} MissingParameters={MissingParameters}",
                    runId.Value,
                    _modelTelemetry.TenantHash(tenantId),
                    agent.Name,
                    notConfigured.ModuleName,
                    agent.ModelId,
                    Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException.ErrorCode,
                    string.Join(",", notConfigured.MissingParameters));
                notConfigured.Data["lari.logged"] = true;
                throw;
            }

            // One Error per failed run: the exception is rethrown and logged with its stack trace by "Run failed". This line only adds
            // the provider and model, so it is a Warning without the exception (the run would otherwise be reported twice).
            _logger?.LogWarning(
                "Chat client resolution failed. RunId={RunId} Agent={AgentName} Tenant={TenantId} Provider={Provider} Model={Model} ExceptionType={ExceptionType}",
                runId.Value,
                agent.Name,
                tenantId,
                agent.ChatClientName,
                agent.ModelId,
                exception.GetType().Name);
            throw;
        }

        if (chatClient is not null
            && !string.IsNullOrWhiteSpace(agent.ModelId)
            && _modelAvailability?.GetKnown(tenantId, agent.ChatClientName, agent.ModelId) is { Status: Lari.AI.Core.Providers.Ports.ModelAvailabilityStatus.Unavailable } unavailableModel)
        {
            var unavailableMessage = unavailableModel.Reason
                ?? $"Model '{agent.ModelId}' is not available for this account. Pick another model for the agent.";
            var unavailableEvent = await FinishAsync(
                runId,
                tenantId,
                AgentRunState.Failed,
                AgentRunEventType.RunFailed,
                unavailableMessage,
                "model_unavailable",
                data: new { reason = "model_unavailable", model = agent.ModelId });
            if (unavailableEvent is not null)
            {
                yield return unavailableEvent;
            }

            yield break;
        }

        DebugLog(
            "Chat client resolved. RunId={RunId} Agent={AgentName} ClientFound={ClientFound} ExecutionPath={ExecutionPath} Provider={Provider} Model={Model}",
            runId.Value,
            agent.Name,
            chatClient is not null,
            chatClient is not null ? "model" : "deterministic",
            agent.ChatClientName,
            agent.ModelId);

        if (await CreateProviderOptionsEventAsync(runId, seq, tenantId, agent, clientResolution, activity) is { } providerOptionsEvent)
        {
            providerOptionsEvent = await PublishEventAsync(providerOptionsEvent, context, cancellationToken);
            yield return providerOptionsEvent;
        }

        // Which loop runs is the caller's decision when it makes one, and inferred otherwise.
        //
        // A tool plan in the input is honoured only when the caller sets Deterministic: the input of
        // a run can come from any user, so its shape must never select tools to run. Auto uses the
        // model when a client resolves. A workflow that requires model reasoning says Model, and
        // fails closed when no client resolves rather than silently running the script instead.
        var useModelLoop = request.ExecutionMode switch
        {
            AgentRunExecutionMode.Model => true,
            AgentRunExecutionMode.Deterministic => false,
            _ => chatClient is not null
        };

        if (useModelLoop && chatClient is null)
        {
            var unavailable = CreateEvent(
                runId,
                await seq.NextAsync(),
                AgentRunEventType.RunFailed,
                $"Agent '{agent.Name}' was asked to run against a model and no chat client resolved.",
                tenantId) with
            {
                Data = new { reason = "model_execution_unavailable", agent.ChatClientName, agent.ModelId }
            };
            var unavailableEvent = await FinishAsync(
                runId,
                tenantId,
                AgentRunState.Failed,
                AgentRunEventType.RunFailed,
                unavailable.Message,
                "model_execution_unavailable",
                data: unavailable.Data);
            if (unavailableEvent is not null)
            {
                yield return unavailableEvent;
            }

            yield break;
        }

        // Each step of the loop runs with this run's span as the current activity (it is lost at every yield).
        await foreach (var evt in LariDiagnostics.WithCurrentActivity(activity, useModelLoop
            ? RunModelLoopAsync(
                // Non-null by the guard above, which fails the run when the model loop was asked for
                // and no client resolved.
                chatClient!,
                context,
                runId,
                seq,
                tenantId,
                request.UserId,
                resumePendingToolCalls: false,
                resumeCheckpoint: null,
                cancellationToken: cancellationToken)
            : RunDeterministicLoopAsync(
                context,
                runId,
                seq,
                tenantId,
                request.UserId,
                request.ExecutionMode == AgentRunExecutionMode.Deterministic,
                cancellationToken)))
        {
            yield return evt;
        }

        // Every path above ends the run through FinishAsync, or pauses it.
        var currentRun = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        var finalState = currentRun?.State ?? AgentRunState.Completed;

        sw.Stop();
        if (finalState == AgentRunState.Failed)
        {
            // The status carries no message: the failure text can hold provider or tool output.
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        }

        LariDiagnostics.RunDurationHistogram.Record(sw.Elapsed.TotalSeconds, new KeyValuePair<string, object?>("agent", agent.Name));
        // FinishAsync already counted a terminal outcome when it ended the run; only a run that stopped without
        // ending (a pause for approval) has no outcome yet. Counting a terminal state here would count it twice.
        if (currentRun is null || !AgentRunTransitions.IsTerminal(finalState))
        {
            LariDiagnostics.RecordRunOutcome(agent.Name, finalState.ToString().ToLowerInvariant());
        }

        DebugLog(
            "Agent execution finished. RunId={RunId} Agent={AgentName} FinalState={FinalState} DurationMilliseconds={DurationMilliseconds}",
            runId.Value,
            agent.Name,
            finalState,
            sw.Elapsed.TotalMilliseconds);
    }

    // --- Real model loop (Milestone 2: Real tool-calling with model loop) ---

    private const string MemorySearchToolName = "search_memory";
    private const string MemorySaveToolName = "save_memory";

    internal const string MemorySaveUnavailableInstruction =
        "You cannot save memories for this user: their access profile does not include using tools. "
        + "If they ask you to remember something, say plainly that it was not saved for that reason "
        + "and that an administrator of the organization can change their profile.";

    /// <summary>
    /// What the model is told to do with what a knowledge search returns: lean on the excerpts, say when they do not answer, and cite
    /// the source. The excerpts themselves are marked as untrusted data by the tool.
    /// </summary>
    private const string KnowledgeAnswerInstruction =
        " Answer from the excerpts a knowledge search returns and name the source (title and page when given) you used."
        + " When the excerpts do not contain the answer, say so instead of answering from memory.";

    private const string KnowledgeSearchToolName = "search_knowledge_base";
    private const string KnowledgeDocumentToolName = "search_document";

    internal const string MemorySearchInstruction =
        "Before you answer that you do not know something, search memory with search_memory if you have not already, "
        + "even when you searched elsewhere and found nothing.";
}
