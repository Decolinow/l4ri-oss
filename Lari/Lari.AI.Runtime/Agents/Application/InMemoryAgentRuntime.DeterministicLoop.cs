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

// Runs that follow a tool plan without a model.
public sealed partial class InMemoryAgentRuntime
{
    private async IAsyncEnumerable<AgentRunEvent> RunDeterministicLoopAsync(
        AgentExecutionContext context,
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        string userId,
        bool honourToolPlan,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = context.Agent;
        var request = context.Request;
        var input = request.Input;
        var loopCount = 0;
        var totalToolCalls = 0;
        var sessionId = Guid.TryParse(request.SessionId, out var parsedSessionId)
            ? parsedSessionId.ToString()
            : string.Empty;

        DebugLog(
            "Deterministic execution loop initialized. RunId={RunId} Agent={AgentName} MaxIterations={MaxIterations} MaxToolCalls={MaxToolCalls} InputCharacters={InputCharacters}",
            runId.Value,
            agent.Name,
            _runtimeLimits.MaxIterations,
            _runtimeLimits.MaxToolCalls,
            input.Length);

        // Only tool output is substituted in this loop, and tool output is untrusted.
        var placeholderContext = new PlaceholderResolutionContext
        {
            PermissionCeiling = request.PermissionCeiling,
            RunId = runId,
            AgentId = agent.Id,
            AgentName = agent.Name,
            TenantId = tenantId,
            UserId = userId,
            SessionId = sessionId,
            Trust = PlaceholderTrust.Untrusted
        };

        // A plan can only use what the model loop would be offered for this agent, tenant and user.
        var eligible = honourToolPlan
            ? (await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId, cancellationToken, knowledgeScope: request.BrandId))
                .Select(function => function.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (loopCount < _runtimeLimits.MaxIterations)
        {
            // The supervisor knows why the run stopped (the caller cancelled, or the time limit fired) and ends it.
            cancellationToken.ThrowIfCancellationRequested();

            // A plan is read once, from the request. Later rounds carry tool output, which is untrusted and
            // must never start a new plan.
            var plan = honourToolPlan && loopCount == 0 ? ParseToolPlan(input) : null;
            if (plan is null)
            {
                DebugLog(
                    "Deterministic execution loop has no tool plan. RunId={RunId} Agent={AgentName} Iteration={Iteration} InputCharacters={InputCharacters}",
                    runId.Value,
                    agent.Name,
                    loopCount + 1,
                    input.Length);
                break;
            }

            DebugLog(
                "Deterministic tool plan parsed. RunId={RunId} Agent={AgentName} Iteration={Iteration} Mode={Mode} ToolCount={ToolCount} ToolIds={ToolIds}",
                runId.Value,
                agent.Name,
                loopCount + 1,
                plan.Mode,
                plan.ToolUseIds.Count,
                string.Join(",", plan.ToolUseIds));

            var toolRequestedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallRequested,
                $"Executing {plan.Mode} tool turns.", tenantId);
            toolRequestedEvent = await PublishEventAsync(toolRequestedEvent, context, cancellationToken);
            yield return toolRequestedEvent;

            var remainingToolBudget = Math.Max(0, _runtimeLimits.MaxToolCalls - totalToolCalls);
            if (remainingToolBudget == 0)
            {
                var limitEvent = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Capped,
                    AgentRunEventType.RunFailed,
                    $"Run stopped: tool call limit ({_runtimeLimits.MaxToolCalls}) reached.",
                    "MaxToolCalls reached",
                    data: new { reason = "tool_call_limit" });
                if (limitEvent is not null)
                {
                    yield return limitEvent;
                }

                yield break;
            }

            var delegation = new PlanDelegation(context, seq);
            var toolResults = await ExecuteToolPlanAsync(
                plan,
                agent,
                eligible,
                runId,
                tenantId,
                userId,
                sessionId,
                remainingToolBudget,
                delegation,
                cancellationToken);
            totalToolCalls += toolResults.Count;

            // The events of delegated children were published when they were produced; they carry lower sequence numbers
            // than the completion of the steps that started them, so they go first.
            while (delegation.Events.Reader.TryRead(out var childEvent))
            {
                yield return childEvent;
            }

            var substitutedResponses = new List<string>();
            foreach (var result in toolResults)
            {
                var toolResponse = await _placeholderSubstitution.SubstituteAsync(
                    result.Response, placeholderContext, cancellationToken);
                substitutedResponses.Add(toolResponse);

                // The outcome travels with the event. Without it a completed-but-failed call is
                // indistinguishable from a successful one in the run history, so a workflow counting
                // ToolCallCompleted reports work that did not happen, hiding failures from the
                // parent workflow.
                var toolCompletedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                    $"Tool {result.ToolUseId} completed.", tenantId) with
                {
                    Data = new
                    {
                        toolUseId = result.ToolUseId,
                        toolName = result.ToolName ?? result.ToolUseId,
                        isError = result.IsError,
                        errorCode = result.ErrorCode,
                        retryable = result.IsRetryable
                    }
                };
                toolCompletedEvent = await PublishEventAsync(toolCompletedEvent, context, cancellationToken);
                yield return toolCompletedEvent;
            }

            input = string.Join(" ", substitutedResponses);
            loopCount++;

            DebugLog(
                "Deterministic tool round completed. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls} NextInputCharacters={InputCharacters}",
                runId.Value,
                agent.Name,
                loopCount,
                totalToolCalls,
                input.Length);
        }

        DebugLog(
            "Deterministic execution loop producing output. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls} OutputCharacters={OutputCharacters}",
            runId.Value,
            agent.Name,
            loopCount,
            totalToolCalls,
            input.Length);

        input = (await GuardOutputAsync(input, context, runId, CancellationToken.None)).Text;
        foreach (var chunk in ChunkResponse(input))
        {
            cancellationToken.ThrowIfCancellationRequested();

            await Task.Yield();

            var deltaEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, chunk, tenantId);
            deltaEvent = await PublishEventAsync(deltaEvent, context, cancellationToken);
            yield return deltaEvent;
        }

        var completedEvent = await FinishAsync(
            runId,
            tenantId,
            AgentRunState.Completed,
            AgentRunEventType.RunCompleted,
            $"Run completed for agent '{agent.Name}'.",
            data: RunCompletedData($"Echo: {input}"));
        if (completedEvent is not null)
        {
            yield return completedEvent;
        }

        DebugLog(
            "Deterministic execution loop completed. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls}",
            runId.Value,
            agent.Name,
            loopCount,
            totalToolCalls);
    }

    /// <summary>
    /// Executes one agent-to-agent delegation: validates depth
    /// and cycle constraints, runs the child agent as a nested run correlated
    /// to the same root, and returns every event produced (the parent's own
    /// <see cref="AgentRunEventType.DelegationStarted"/>/<c>Completed</c>
    /// bookends plus the child's full event stream) together with the typed
    /// outcome to feed back into the parent's model context.
    /// </summary>
    /// <summary>
    /// The request a delegated child is started with. Shared by the first start and by the
    /// approval pause, so a child resumed later keeps the same delegation correlation.
    /// </summary>
    /// <summary>
    /// Repairs a loaded history. When the run resumes a paused round, the round's assistant message is stored without
    /// its results on purpose (the loop adds the real ones), so that trailing message is left out of the repair.
    /// </summary>
    /// <summary>
    /// Restores the order of a conversation in which runs overlapped, which happens when a new message starts a run while an earlier
    /// run of the session is paused or resuming. A tool message is put back right after the assistant message of its own run that
    /// made the calls, so every run's rounds stay whole. A resumed run reads the conversation only up to its paused round: what was
    /// said after it paused is not part of its context. A conversation whose runs did not overlap is returned as it was stored.
    /// </summary>
    private static List<ChatMessageRecord> OrderHistoryByRun(
        IReadOnlyList<ChatMessageRecord> history, AgentRunId runId, ToolCallCheckpoint? resumeCheckpoint)
    {
        var ordered = new List<ChatMessageRecord>(history.Count);
        foreach (var record in history)
        {
            var at = ordered.Count;
            var results = record.Role == ChatRole.Tool && record.RunId is not null
                ? record.AIContents.OfType<FunctionResultContent>().Select(result => result.CallId).ToHashSet(StringComparer.Ordinal)
                : [];
            if (results.Count > 0)
            {
                var call = ordered.FindLastIndex(earlier => earlier.RunId == record.RunId
                    && earlier.Role == ChatRole.Assistant
                    && earlier.AIContents.OfType<FunctionCallContent>().Any(made => results.Contains(made.CallId)));
                if (call >= 0)
                {
                    at = call + 1;
                    while (at < ordered.Count && ordered[at].Role == ChatRole.Tool && ordered[at].RunId == record.RunId)
                    {
                        at++;
                    }
                }
            }

            ordered.Insert(at, record);
        }

        if (resumeCheckpoint is { Calls.Count: > 0 })
        {
            var pausedIds = resumeCheckpoint.Calls.Select(call => call.CallId).ToHashSet(StringComparer.Ordinal);
            var paused = ordered.FindLastIndex(record => record.RunId == runId.Value
                && record.Role == ChatRole.Assistant
                && record.AIContents.OfType<FunctionCallContent>().Any(call => pausedIds.Contains(call.CallId)));
            if (paused >= 0)
            {
                // What this run itself stored after the call is kept.
                var later = ordered.GetRange(paused + 1, ordered.Count - paused - 1).Where(record => record.RunId == runId.Value).ToList();
                ordered.RemoveRange(paused + 1, ordered.Count - paused - 1);
                ordered.AddRange(later);
            }
        }

        return ordered;
    }

    private static List<ChatMessage> SanitizeLoadedHistory(
        List<ChatMessage> history, ToolCallCheckpoint? resumeCheckpoint, IReadOnlySet<string>? awaitingApproval = null)
    {
        if (resumeCheckpoint is { Calls.Count: > 0 } && history.Count > 0)
        {
            var pausedIds = resumeCheckpoint.Calls.Select(call => call.CallId).ToHashSet(StringComparer.Ordinal);
            var last = history[^1];
            var lastCalls = last.Role == ChatRole.Assistant
                ? last.Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToList()
                : [];
            if (lastCalls.Count > 0 && lastCalls.All(pausedIds.Contains))
            {
                var head = ToolPairSanitizer.Sanitize(history.GetRange(0, history.Count - 1), awaitingApproval).ToList();
                head.Add(last);
                return head;
            }
        }

        return ToolPairSanitizer.Sanitize(history, awaitingApproval).ToList();
    }
}
