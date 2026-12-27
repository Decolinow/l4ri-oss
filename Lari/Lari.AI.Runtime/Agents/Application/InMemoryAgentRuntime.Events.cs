using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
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

// Publishing events, running hooks and executing the calls of a tool plan.
public sealed partial class InMemoryAgentRuntime
{
    /// <summary>
    /// Stamps <see cref="AgentRunEvent.RootRunId"/>/<see cref="AgentRunEvent.ParentRunId"/>
    /// from the delegation correlation carried on <paramref name="context"/>'s
    /// request before publishing, then returns the enriched
    /// event so the caller yields the same correlated instance it just
    /// published rather than the bare one it built.
    /// </summary>
    private async ValueTask<AgentRunEvent> PublishEventAsync(AgentRunEvent runEvent, AgentExecutionContext context, CancellationToken cancellationToken)
    {
        var enrichedEvent = await GuardEventArgumentsAsync(EnrichForRun(runEvent, context), context, cancellationToken);

        await PublishFencedAsync(enrichedEvent, cancellationToken);
        // A chunk of text is not an event a hook can be bound to (the admin API refuses it): no hook pass is spent on one.
        if (enrichedEvent.Type is not (AgentRunEventType.OutputDeltaProduced or AgentRunEventType.ReasoningDeltaProduced))
        {
            await RunHooksAsync(enrichedEvent, context, cancellationToken);
        }

        return enrichedEvent;
    }

    private static AgentRunEvent EnrichForRun(AgentRunEvent runEvent, AgentExecutionContext context)
        => runEvent with
        {
            RootRunId = runEvent.RootRunId ?? context.Request.RootRunId ?? context.RunId,
            ParentRunId = runEvent.ParentRunId ?? context.Request.ParentRunId,
            AgentName = runEvent.AgentName ?? context.Agent.Name,
            SessionId = runEvent.SessionId ?? context.Request.SessionId
        };

    /// <summary>
    /// Runs the hooks that match an event that was published elsewhere and is not published again here: the
    /// <c>ApprovalDecided</c> event is published by the approval routes (any replica), and the replica that resumes the
    /// run hands the decision to the hooks, because only that replica holds the run's agent definition and context.
    /// </summary>
    private Task RunHooksOnlyAsync(AgentRunEvent runEvent, AgentExecutionContext context, CancellationToken cancellationToken)
        => RunHooksAsync(EnrichForRun(runEvent, context), context, cancellationToken);

    private async Task RunHooksAsync(AgentRunEvent enrichedEvent, AgentExecutionContext context, CancellationToken cancellationToken)
    {
        if (_hookService != null)
        {
            // The event is already published. A hook that fails, or that takes longer than the hook time limit, is
            // logged and does not change the run. The limit is always set: a terminal event is published without a
            // caller token, so it is the only bound there.
            using var hookCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            hookCts.CancelAfter(_hookTimeout);
            try
            {
                await _hookService.ProcessEventAsync(context, enrichedEvent, new HookRunEventSink(this, enrichedEvent), hookCts.Token);
            }
            catch (OperationCanceledException) when (hookCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(
                    "Hook processing for event {EventType} of run {RunId} exceeded {TimeoutSeconds} seconds and was abandoned.",
                    enrichedEvent.Type,
                    enrichedEvent.RunId.Value,
                    _hookTimeout.TotalSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(
                    ex,
                    "Hook processing failed for event {EventType} of run {RunId}.",
                    enrichedEvent.Type,
                    enrichedEvent.RunId.Value);
            }
        }
    }

    /// <summary>
    /// Publishes the run events that report a hook (<c>HookStarted</c>, <c>HookCompleted</c>, <c>HookFailed</c>) on the stream of the run
    /// whose event the hook is running for. Each event is numbered from the run's sequence counter, stamped with the same correlation as
    /// <see cref="PublishEventAsync"/>, and published directly: it never goes through the hook service again, so a hook cannot trigger
    /// hooks. A hook of a delegated child run is also projected onto the root run's stream (<c>RunId</c> = root, <c>SourceRunId</c> =
    /// the child), as the child's other events are, because the root's history is what the events API and the trace read; the hook
    /// events are not part of the yielded stream the parent projects from. A failure to publish is logged and swallowed: reporting a
    /// hook must not change the run.
    /// </summary>
    private sealed class HookRunEventSink(InMemoryAgentRuntime runtime, AgentRunEvent trigger) : IHookRunEventSink
    {
        public async ValueTask PublishAsync(AgentRunEventType type, string message, object data, CancellationToken cancellationToken = default)
        {
            try
            {
                var sequence = await runtime.NextHookSequenceAsync(trigger.RunId, cancellationToken);
                var hookEvent = CreateEvent(trigger.RunId, sequence, type, message, trigger.TenantId) with
                {
                    RootRunId = trigger.RootRunId,
                    ParentRunId = trigger.ParentRunId,
                    AgentName = trigger.AgentName,
                    SessionId = trigger.SessionId,
                    Data = data
                };
                await runtime.PublishFencedAsync(hookEvent, cancellationToken);

                if (trigger.RootRunId is { } rootRunId && rootRunId != trigger.RunId)
                {
                    var projected = hookEvent with
                    {
                        EventId = Guid.CreateVersion7(),
                        RunId = rootRunId,
                        SourceRunId = trigger.RunId,
                        Sequence = await runtime.NextHookSequenceAsync(rootRunId, cancellationToken)
                    };
                    await runtime.PublishFencedAsync(projected, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                runtime._logger?.LogWarning(
                    "A hook run event ({EventType}) of run {RunId} was not published: {ErrorType}.",
                    type,
                    trigger.RunId.Value,
                    ex.GetType().Name);
            }
        }
    }

    private async Task<IReadOnlyList<ToolInvocationResult>> ExecuteToolPlanAsync(
        ToolExecutionPlan plan,
        AgentDefinition agent,
        IReadOnlySet<string> eligible,
        AgentRunId runId,
        string tenantId,
        string userId,
        string sessionId,
        int remainingToolBudget,
        PlanDelegation delegation,
        CancellationToken cancellationToken)
    {
        var boundedToolIds = plan.ToolUseIds.Take(remainingToolBudget).ToArray();
        if (boundedToolIds.Length == 0)
        {
            return Array.Empty<ToolInvocationResult>();
        }

        // Every step gets its own tool-use id, which is also its idempotency key: the first call of a tool
        // keeps the bare name and the n-th is "<name>#<n>", so a repeated tool never replays an earlier result.
        var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var toolUseIds = boundedToolIds
            .Select(toolCall =>
            {
                var separator = toolCall.IndexOf('|');
                var name = (separator < 0 ? toolCall : toolCall[..separator]).Trim();
                var occurrence = occurrences.GetValueOrDefault(name) + 1;
                occurrences[name] = occurrence;
                return occurrence == 1 ? name : $"{name}#{occurrence}";
            })
            .ToArray();

        if (plan.Mode == "parallel")
        {
            // A plan with more tools than the parallel limit runs in consecutive batches of that size: every planned tool runs.
            var batchSize = Math.Max(1, delegation.Context.Limits.MaxParallelToolCalls);
            var parallelResults = new List<ToolInvocationResult>(boundedToolIds.Length);
            for (var start = 0; start < boundedToolIds.Length; start += batchSize)
            {
                var batchStart = start;
                var invocations = boundedToolIds
                    .Skip(batchStart)
                    .Take(batchSize)
                    .Select((toolCall, offset) => InvokeToolCallAsync(
                        toolCall,
                        toolUseIds[batchStart + offset],
                        agent,
                        eligible,
                        runId,
                        tenantId,
                        userId,
                        sessionId,
                        delegation,
                        cancellationToken).AsTask())
                    .ToArray();
                parallelResults.AddRange(await Task.WhenAll(invocations));
            }

            return parallelResults;
        }

        var sequentialResults = new List<ToolInvocationResult>();
        for (var index = 0; index < boundedToolIds.Length; index++)
        {
            var toolCall = boundedToolIds[index];
            var result = await InvokeToolCallAsync(
                toolCall,
                toolUseIds[index],
                agent,
                eligible,
                runId,
                tenantId,
                userId,
                sessionId,
                delegation,
                cancellationToken);
            sequentialResults.Add(result);
        }

        return sequentialResults;
    }

    private async ValueTask<ToolInvocationResult> InvokeToolCallAsync(
        string toolCall,
        string toolUseId,
        AgentDefinition agent,
        IReadOnlySet<string> eligible,
        AgentRunId runId,
        string tenantId,
        string userId,
        string sessionId,
        PlanDelegation delegation,
        CancellationToken cancellationToken)
    {
        var separatorIndex = toolCall.IndexOf('|');
        var plannedName = (separatorIndex < 0 ? toolCall : toolCall[..separatorIndex]).Trim();
        if (plannedName.StartsWith(DelegationAliasPrefix, StringComparison.OrdinalIgnoreCase)
            || plannedName.StartsWith(DelegationFunctionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var target = await FindPlanDelegationTargetAsync(delegation, plannedName, agent, tenantId, userId, cancellationToken);
            if (target is not null)
            {
                return await DelegateFromPlanAsync(
                    delegation,
                    target,
                    plannedName,
                    toolUseId,
                    separatorIndex < 0 ? "{}" : toolCall[(separatorIndex + 1)..].Trim(),
                    runId,
                    tenantId,
                    userId,
                    sessionId,
                    cancellationToken);
            }
        }

        if (!eligible.Contains(plannedName))
        {
            return new ToolInvocationResult(
                toolUseId,
                $"Tool '{plannedName}' is not enabled for agent '{agent.Name}' in this run.",
                IsError: true)
            {
                ToolName = plannedName
            };
        }

        string toolName;
        string arguments;
        if (separatorIndex < 0)
        {
            toolName = toolCall;
            arguments = "{}";
        }
        else
        {
            toolName = toolCall[..separatorIndex].Trim();
            arguments = toolCall[(separatorIndex + 1)..].Trim();

            // A malformed argument string is bad input, not a broken program. It used to reach the
            // invoker, throw a JsonException from deserialization, and be rethrown by
            // the plan path, which failed the specialist run, the delegating tool call and
            // the root run, from one badly composed plan. Returning an error result keeps the failure
            // where it happened and lets the rest of the plan run.
            if (DescribeMalformedArguments(arguments) is { } malformed)
            {
                return new ToolInvocationResult(
                    toolUseId,
                    $"Tool arguments for '{toolName}' are not a JSON object: {malformed}",
                    IsError: true)
                {
                    ToolName = toolName
                };
            }
        }

        var context = new ToolInvocationContext(toolUseId, toolName, arguments, runId, tenantId)
        {
            UserId = userId,
            SessionId = sessionId,
            WorkspaceSessionId = delegation.Context.Request.WorkspaceSessionId,
            RootRunId = delegation.Context.Request.RootRunId,
            FromDeterministicPlan = true,
            BrandId = delegation.Context.Request.BrandId,
            PermissionCeiling = delegation.Context.Request.PermissionCeiling,
            ChannelId = delegation.Context.Request.ChannelId,
            InputOrigin = delegation.Context.Request.InputOrigin
        };
        // The plan numbers the repeats of a tool ("name#2"), which is what the agent's limit for that tool counts.
        var repeat = toolUseId.LastIndexOf('#');
        var occurrence = repeat > 0 && int.TryParse(toolUseId[(repeat + 1)..], out var parsed) ? parsed : 1;
        if (agent.FindToolLimit(toolName)?.MaxCalls is { } maxToolUses && occurrence > maxToolUses)
        {
            return new ToolInvocationResult(toolUseId, $"'{toolName}' may be called {maxToolUses} time(s) in one run of this agent.", IsError: true)
            {
                ToolName = toolName
            };
        }

        var prepared = await _toolPipeline.PrepareAsync(
            new ToolCallRequest(context, ToolCallOrigin.DeterministicPlan)
            {
                TurnTimeLimit = ToolTimeLimit(agent, toolName, delegation.Context.Limits),
                RequireApprovalForChanges = delegation.Context.Request.RequireApprovalForChanges,
                Agent = agent,
                MaxInlineCharacters = _contextOptions.MaxToolResponseCharacters
            },
            cancellationToken);

        if (prepared.Descriptor is { ExecutionMode: ToolExecutionMode.Background })
        {
            // A plan runs its steps in order and uses their results; a background tool returns none, so it has no place in one.
            return BackgroundToolNotAvailable(context.ToolUseId, toolName, "a deterministic plan");
        }

        if (prepared.Status == ToolCallStatus.ApprovalRequired)
        {
            return DeterministicApprovalRequired(context);
        }

        if (prepared.Status == ToolCallStatus.Denied)
        {
            // The reason alone is the result of a denied plan step.
            return new ToolInvocationResult(toolUseId, prepared.Reason ?? "Authorization denied.", IsError: true);
        }

        var outcome = await _toolPipeline.InvokeAsync(prepared, cancellationToken);
        if (outcome.Error is { } failure)
        {
            // A tool that throws fails the run, as it always did for a plan; the step is already recorded.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return outcome.Result;
    }

    private static ToolInvocationResult BackgroundToolNotAvailable(string toolUseId, string toolName, string origin)
        => new(
            toolUseId,
            $"Tool '{toolName}' runs in the background and cannot be called from {origin}; it was not run.",
            IsError: true)
        {
            ToolName = toolName,
            ErrorCode = ToolErrorCodes.NotVisible
        };

    private static ToolInvocationResult DeterministicApprovalRequired(ToolInvocationContext context)
        => new(
            context.ToolUseId,
            $"Tool '{context.ToolName}' requires human approval and cannot run in a deterministic plan. Use the model approval workflow.",
            IsError: true)
        {
            ToolName = context.ToolName
        };

    private const string DelegationAliasPrefix = "agent_";
    private const string DelegationFunctionPrefix = "delegate_to_";

    /// <summary>What the steps of one plan share when they delegate: the run's context and sequence, the delegation budget and the event channel.</summary>
    private sealed class PlanDelegation(AgentExecutionContext context, RunSequencer seq)
    {
        private Task<IReadOnlyList<AgentDefinition>>? _targets;

        public AgentExecutionContext Context { get; } = context;

        public RunSequencer Seq { get; } = seq;

        /// <summary>Events of the delegated children, yielded by the loop once the round's steps have finished.</summary>
        public Channel<AgentRunEvent> Events { get; } = Channel.CreateUnbounded<AgentRunEvent>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>Delegations started by this plan; compared with the runtime's child-agent limit.</summary>
        public int Started;

        /// <summary>The delegation targets, resolved once for all steps of the plan.</summary>
        public Task<IReadOnlyList<AgentDefinition>> GetTargetsAsync(Func<Task<IReadOnlyList<AgentDefinition>>> resolve) =>
            LazyInitializer.EnsureInitialized(ref _targets, resolve)!;
    }

    /// <summary>
    /// The delegation target a plan step names, or null when the name is not a permitted target of the agent. A step names its
    /// target as <c>delegate_to_*</c> (the function name the model would be offered) or as the older <c>agent_*</c> alias (the
    /// agent's name with spaces replaced by underscores). Both resolve only among the agent's delegation targets, so the edges,
    /// the tenant and the caller's permission apply exactly as they do to a model-driven delegation.
    /// </summary>
    private async Task<AgentDefinition?> FindPlanDelegationTargetAsync(
        PlanDelegation delegation,
        string plannedName,
        AgentDefinition agent,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var targets = await delegation.GetTargetsAsync(
            () => ResolveDelegationTargetsAsync(agent, tenantId, userId, cancellationToken, delegation.Context.Request.BrandId).AsTask());
        if (plannedName.StartsWith(DelegationAliasPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = plannedName[DelegationAliasPrefix.Length..];
            var matches = targets
                .Where(target => string.Equals(target.Name.Replace(' ', '_'), suffix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        return NameDelegationFunctions(targets)
            .FirstOrDefault(pair => string.Equals(pair.FunctionName, plannedName, StringComparison.Ordinal)).Target;
    }

    /// <summary>
    /// Runs one delegation step of a deterministic plan through the delegation coordinator. The child is deterministic as well,
    /// because the plan that started it is a caller decision, and it never receives the parent's session.
    /// </summary>
    private async ValueTask<ToolInvocationResult> DelegateFromPlanAsync(
        PlanDelegation delegation,
        AgentDefinition target,
        string toolName,
        string toolUseId,
        string argumentsJson,
        AgentRunId runId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        ToolInvocationResult Error(string text) => new(toolUseId, text, IsError: true) { ToolName = toolName };

        if (DescribeMalformedArguments(argumentsJson) is { } malformed)
        {
            return Error($"Tool arguments for '{toolName}' are not a JSON object: {malformed}");
        }

        string? task = null;
        using (var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson))
        {
            foreach (var key in new[] { "input", "task" })
            {
                if (document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    task = value.GetString();
                    break;
                }
            }
        }

        if (task is null)
        {
            return Error($"Delegation step '{toolName}' needs a text in 'input' (or 'task').");
        }

        var invocation = new ToolInvocationContext(toolUseId, toolName, argumentsJson, runId, tenantId)
        {
            UserId = userId,
            SessionId = sessionId,
            ParentChatClientName = delegation.Context.Agent.ChatClientName,
            ParentModelId = delegation.Context.Agent.ModelId,
            BrandId = delegation.Context.Request.BrandId,
            PermissionCeiling = delegation.Context.Request.PermissionCeiling,
            ChannelId = delegation.Context.Request.ChannelId,
            InputOrigin = delegation.Context.Request.InputOrigin
        };
        if (!await _toolExposurePolicy.CanRunAgentAsync(target, invocation, cancellationToken))
        {
            return Error($"Authorization denied: the requesting user is not permitted to execute delegated agent '{target.Name}'.");
        }

        if (Interlocked.Increment(ref delegation.Started) > delegation.Context.Limits.MaxChildAgents)
        {
            return Error($"Delegation rejected: max child agents ({delegation.Context.Limits.MaxChildAgents}) reached.");
        }

        var outcome = await ExecuteDelegationAsync(
            delegation.Context,
            delegation.Seq,
            runId,
            tenantId,
            userId,
            target.Id,
            target.Name,
            toolUseId,
            task,
            delegation.Events.Writer,
            cancellationToken,
            completeWriter: false,
            executionMode: AgentRunExecutionMode.Deterministic);
        var answer = string.IsNullOrEmpty(outcome.Answer) && outcome.IsError
            ? $"Delegated agent '{target.Name}' did not complete."
            : outcome.Answer;
        return new ToolInvocationResult(toolUseId, answer, outcome.IsError) { ToolName = toolName };
    }
}
