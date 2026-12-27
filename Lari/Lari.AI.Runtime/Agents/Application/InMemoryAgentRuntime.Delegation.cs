using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Domain;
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

// Delegating to another agent.
public sealed partial class InMemoryAgentRuntime
{
    /// <summary>What the model is told once the request has used up its questions, so it does not go on asking in plain text.</summary>
    private const string SpentQuestionsNote =
        "The user was already asked every question this request allows. Do not ask for anything else, in text or with a tool: "
        + "deliver the result now, state what you assumed and mark missing facts as placeholders. "
        + "When a text or a draft was asked for, write the draft itself, not a list of what is missing.";

    private static readonly JsonSerializerOptions SpentQuestionsJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private bool QuestionsAreSpent(AgentRunRequest request)
        => request.AllowsUserQuestions && request.RootBudget is { UserQuestions: > 0 } budget && budget.UserQuestions >= _userQuestions.MaxPerRun;

    // The parent writes the task and can leave this out, so the runtime adds it.
    private string WithSpentQuestions(AgentRunRequest parent, string input)
        => QuestionsAreSpent(parent) ? $"{input}\n\n{SpentQuestionsNote}" : input;

    private static AgentRunRequest CreateChildRequest(
        AgentExecutionContext context,
        AgentRunId parentRunId,
        AgentRunId childRunId,
        AgentId targetAgentId,
        string tenantId,
        string userId,
        string task,
        string previewSource,
        AgentRunExecutionMode executionMode = AgentRunExecutionMode.Auto,
        DelegationOptions? options = null)
    {
        var currentChain = context.Request.DelegationChain.Count > 0
            ? context.Request.DelegationChain
            : [context.Agent.Id];

        // Deliberately no SessionId: the child receives an explicit, scoped task
        // rather than the parent's full chat history.
        return new AgentRunRequest(targetAgentId, task)
        {
            // A copy of a draft under test is the draft, never the saved agent in its place.
            VersionId = targetAgentId == context.Agent.Id ? AgentDraftVersions.PinOf(context.Agent.VersionId) : null,
            InputPreviewSource = previewSource,
            ExecutionMode = executionMode,
            RunId = childRunId.Value,
            TenantId = tenantId,
            UserId = userId,
            WorkspaceSessionId = context.Request.WorkspaceSessionId ?? context.Request.SessionId,
            RootRunId = context.Request.RootRunId ?? parentRunId,
            ParentRunId = parentRunId,
            DelegationDepth = context.Request.DelegationDepth + 1,
            DelegationChain = [.. currentChain, targetAgentId],
            ParentChatClientName = context.Agent.ChatClientName,
            ParentModelId = context.Agent.ModelId,
            // A copy of the agent runs on the provider and model of this run, or on the model it was given.
            ChatClientNameOverride = options?.ChatClientName,
            ModelIdOverride = options?.ModelId,
            ReasoningEffortOverride = options?.Effort,
            ContinuesRunId = options?.Continues?.Id,
            RetainTranscript = context.Agent.AllowDelegationContinuation,
            // A child of a deterministic plan has no model turn that a later answer could continue.
            AllowsUserQuestions = executionMode != AgentRunExecutionMode.Deterministic && context.Request.AllowsUserQuestions,
            // The brand and the tree-wide counters belong to the root run: every descendant shares them.
            BrandId = context.Request.BrandId,
            PermissionCeiling = options?.Continues is { } continued
                ? PermissionCeilings.Narrow(context.Request.PermissionCeiling, continued.PermissionCeiling)
                : context.Request.PermissionCeiling,
            // A run that must ask before changing anything hands that to every run under it.
            RequireApprovalForChanges = context.Request.RequireApprovalForChanges
                || options?.Continues is { RequireApprovalForChanges: true },
            // A continued run that had to ask keeps asking.
            ChangeToolsWithoutApproval = options?.Continues is { RequireApprovalForChanges: true }
                ? null
                : context.Request.ChangeToolsWithoutApproval,
            ChannelId = context.Request.ChannelId,
            InputOrigin = context.Request.InputOrigin,
            RootBudget = context.Request.RootBudget,
            // A run that may wait for batch processing lets the agents it delegates to wait too.
            BatchProcessing = context.Request.BatchProcessing
        };
    }

    /// <summary>
    /// The input text of the child run: the task itself when no <see cref="IDelegationInputFormatter"/> is registered,
    /// otherwise what the formatter returns for the ids, names and the task of this delegation. A null or blank result
    /// is an error, so a child is never started without input.
    /// </summary>
    private async ValueTask<string> FormatDelegationInputAsync(
        AgentExecutionContext context,
        AgentRunId runId,
        string tenantId,
        AgentId targetAgentId,
        string targetAgentName,
        int childDepth,
        string task,
        CancellationToken cancellationToken)
    {
        if (_delegationInputFormatter is null)
        {
            return task;
        }

        var target = await _agentRegistry.GetAsync(targetAgentId, tenantId, null, cancellationToken).ConfigureAwait(false);
        var request = new DelegationInputRequest(
            tenantId,
            runId,
            context.Request.RootRunId ?? runId,
            context.Agent.Id,
            targetAgentId,
            target?.Name ?? targetAgentName,
            target?.OwnerModule,
            childDepth,
            task);
        var formatted = await _delegationInputFormatter.FormatAsync(request, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(formatted))
        {
            throw new InvalidOperationException("The delegation input formatter returned no text.");
        }

        return formatted;
    }

    /// <summary>
    /// One delegation call of a group the model loop starts together: the call, its target, and what became of it. A call that was
    /// refused has a <see cref="Refusal"/> text and no invocation; one that started has an <see cref="Invocation"/> and, once it has
    /// finished or paused, an <see cref="Outcome"/>.
    /// </summary>
    private sealed class DelegationGroupMember(
        FunctionCallContent call,
        DelegateAIFunction function,
        ToolInvocationContext context,
        string targetName,
        List<DelegationGroupMember> group)
    {
        public FunctionCallContent Call { get; } = call;

        public DelegateAIFunction Function { get; } = function;

        public ToolInvocationContext Context { get; } = context;

        public string TargetName { get; } = targetName;

        /// <summary>Every member of the group, in the order the calls were asked.</summary>
        public List<DelegationGroupMember> Group { get; } = group;

        public string? Refusal { get; set; }

        public Task<DelegationOutcome>? Invocation { get; set; }

        public DelegationOutcome? Outcome { get; set; }
    }

    private async Task<DelegationOutcome> ExecuteDelegationAsync(
        AgentExecutionContext context,
        RunSequencer seq,
        AgentRunId runId,
        string tenantId,
        string userId,
        AgentId targetAgentId,
        string targetAgentName,
        string toolCallId,
        string task,
        ChannelWriter<AgentRunEvent> eventWriter,
        CancellationToken cancellationToken,
        bool completeWriter = true,
        AgentRunExecutionMode executionMode = AgentRunExecutionMode.Auto,
        System.Diagnostics.Activity? parentActivity = null,
        DelegationOptions? options = null)
    {
        var continuesRunId = options?.Continues?.Id.Value;
        try
        {
            var currentChain = context.Request.DelegationChain.Count > 0
                ? context.Request.DelegationChain
                : [context.Agent.Id];
            var childDepth = context.Request.DelegationDepth + 1;

            if (childDepth > context.Limits.MaxDelegationDepth)
            {
                var reason = $"Delegation to agent '{targetAgentId.Value}' rejected: maximum delegation depth ({context.Limits.MaxDelegationDepth}) exceeded.";
                DebugLog(
                    "Delegation rejected by depth limit. RunId={RunId} Agent={AgentName} TargetAgentId={TargetAgentId} TargetAgent={TargetAgentName} ChildDepth={ChildDepth} MaxDelegationDepth={MaxDelegationDepth}",
                    runId.Value,
                    context.Agent.Name,
                    targetAgentId.Value,
                    targetAgentName,
                    childDepth,
                    context.Limits.MaxDelegationDepth);
                var rejectedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted, reason, tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        task,
                        isError = true
                    }
                };
                rejectedEvent = await PublishEventAsync(rejectedEvent, context, cancellationToken);
                await eventWriter.WriteAsync(rejectedEvent, cancellationToken);
                return new DelegationOutcome(targetAgentId, AgentRunId.Empty, AgentRunState.Failed, reason);
            }

            // An agent that opted in may appear twice: itself and one copy.
            var selfCopy = context.Agent.AllowSelfDelegation
                && targetAgentId == context.Agent.Id
                && currentChain.Count(id => id == targetAgentId) == 1;
            if (!selfCopy && currentChain.Contains(targetAgentId))
            {
                var reason = $"Delegation to agent '{targetAgentId.Value}' rejected: would create a delegation cycle.";
                DebugLog(
                    "Delegation rejected by cycle check. RunId={RunId} Agent={AgentName} TargetAgentId={TargetAgentId} TargetAgent={TargetAgentName} DelegationChain={DelegationChain}",
                    runId.Value,
                    context.Agent.Name,
                    targetAgentId.Value,
                    targetAgentName,
                    string.Join(",", currentChain.Select(agentId => agentId.Value)));
                var rejectedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted, reason, tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        task,
                        isError = true
                    }
                };
                rejectedEvent = await PublishEventAsync(rejectedEvent, context, cancellationToken);
                await eventWriter.WriteAsync(rejectedEvent, cancellationToken);
                return new DelegationOutcome(targetAgentId, AgentRunId.Empty, AgentRunState.Failed, reason);
            }

            // The host may shape the child's input (see IDelegationInputFormatter). Without a formatter the task is passed
            // unchanged. A failure here ends only this delegation: no child run exists yet.
            string childInput;
            try
            {
                childInput = await FormatDelegationInputAsync(
                    context, runId, tenantId, targetAgentId, targetAgentName, childDepth, task, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger?.LogError(
                    ex,
                    "Delegation input formatter failed for run {RunId}, target agent {TargetAgentId}.",
                    runId.Value,
                    targetAgentId.Value);
                var failedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                    DelegationInputErrors.Message, tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        task,
                        errorCode = DelegationInputErrors.Code,
                        isError = true
                    }
                };
                failedEvent = await PublishEventAsync(failedEvent, context, cancellationToken);
                await eventWriter.WriteAsync(failedEvent, cancellationToken);
                return new DelegationOutcome(targetAgentId, AgentRunId.Empty, AgentRunState.Failed, DelegationInputErrors.Message);
            }

            var childRunId = AgentRunId.Create();

            // The child's AgentRun span starts under this one: the child run is iterated below, in this method's context.
            using var delegationActivity = LariDiagnostics.StartDelegation(
                runId.Value.ToString(), childRunId.Value.ToString(), targetAgentId.Value.ToString(), toolCallId, parentActivity);
            try
            {
                var target = await _agentRegistry.GetAsync(
                    targetAgentId,
                    tenantId,
                    null,
                    cancellationToken).ConfigureAwait(false);
                DebugLog(
                    "Delegated child starting. ParentRunId={ParentRunId} RootRunId={RootRunId} ParentAgent={ParentAgentName} ChildRunId={ChildRunId} TargetAgentId={TargetAgentId} TargetAgent={TargetAgentName} ChildDepth={ChildDepth} Provider={Provider} Model={Model} TaskCharacters={TaskCharacters}",
                    runId.Value,
                    context.Request.RootRunId?.Value ?? runId.Value,
                    context.Agent.Name,
                    childRunId.Value,
                    targetAgentId.Value,
                    targetAgentName,
                    childDepth,
                    context.Agent.ChatClientName,
                    context.Agent.ModelId,
                    task.Length);
                var startedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationStarted,
                    $"Delegating to agent '{targetAgentName}'.", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        task,
                        childRunId = childRunId.Value,
                        continuesRunId
                    }
                };
                startedEvent = await PublishEventAsync(startedEvent, context, cancellationToken);
                await eventWriter.WriteAsync(startedEvent, cancellationToken);

                // Deliberately no SessionId: the child must receive an
                // explicit, scoped task rather than the parent's full chat history.
                var childRequest = CreateChildRequest(
                    context,
                    runId,
                    childRunId,
                    targetAgentId,
                    tenantId,
                    userId,
                    WithSpentQuestions(context.Request, childInput),
                    task,
                    executionMode,
                    options);
                childRequest = await WithConversationFilesAsync(childRequest, runId, target, cancellationToken);

                // The child's record carries its link to this run from the moment it is created, so an approval given
                // while it is still streaming resumes it correlated, on any node. The answer of this first run is kept
                // locally; a resumed child's answer is read back from its event log.
                var answerText = new System.Text.StringBuilder();

                var childStatus = AgentRunState.Failed;
                var childCutOff = false;
                string? childFailureMessage = null;
                var childEventCount = 0;
                var projectedEventCount = 0;

                await foreach (var childEvent in RunAsync(childRequest, cancellationToken))
                {
                    childEventCount++;
                    // Forward the native stream event immediately. This is what
                    // makes direct consumers (gRPC/channel callers) observe the
                    // delegated tree while the child is still running.
                    await eventWriter.WriteAsync(childEvent, cancellationToken);

                    if (childEvent.Type is not (AgentRunEventType.OutputDeltaProduced
                        or AgentRunEventType.ReasoningDeltaProduced))
                    {
                        DebugLog(
                            "Delegated child event observed. ParentRunId={ParentRunId} ChildRunId={ChildRunId} EventType={EventType} Sequence={Sequence} SourceRunId={SourceRunId} Agent={AgentName}",
                            runId.Value,
                            childEvent.RunId.Value,
                            childEvent.Type,
                            childEvent.Sequence,
                            childEvent.SourceRunId?.Value,
                            childEvent.AgentName ?? targetAgentName);
                    }

                    // The child has its own event stream, but the chat subscribes
                    // to the root run. Mirror non-terminal events into that root
                    // stream as soon as each one arrives. Only events owned by the
                    // immediate child are projected here: descendant events have
                    // already been projected once by the intermediate child and
                    // projecting native descendants again would duplicate them at
                    // the root.
                    if (childEvent.RunId == childRunId
                        && childEvent.Type is not (AgentRunEventType.RunCompleted
                            or AgentRunEventType.RunFailed
                            or AgentRunEventType.RunCancelled
                            or AgentRunEventType.BudgetExceeded
                            or AgentRunEventType.ContextLimitExceeded))
                    {
                        var projectedChildEvent = childEvent with
                        {
                            // A projection is a distinct delivery record. It
                            // must not reuse the native child's EventId, otherwise
                            // idempotent durable storage would treat the root copy
                            // as a duplicate and drop it from the root history.
                            EventId = Guid.CreateVersion7(),
                            RunId = runId,
                            // A nested event may already be projected once by the
                            // intermediate child run. Preserve the original source
                            // run so the root timeline can keep each agent's
                            // activity in the correct delegation card.
                            SourceRunId = childEvent.SourceRunId ?? childEvent.RunId,
                            Sequence = await seq.NextAsync(),
                            AgentName = childEvent.AgentName ?? targetAgentName
                        };
                        projectedChildEvent = await PublishEventAsync(
                            projectedChildEvent,
                            context,
                            cancellationToken);
                        await eventWriter.WriteAsync(projectedChildEvent, cancellationToken);
                        projectedEventCount++;
                    }

                    switch (childEvent.Type)
                    {
                        case AgentRunEventType.OutputDeltaProduced
                            when childEvent.RunId == childRunId && childEvent.SourceRunId is null:
                            answerText.Append(childEvent.Message);
                            break;
                        case AgentRunEventType.RunCompleted when childEvent.RunId == childRunId:
                            childStatus = AgentRunState.Completed;
                            childCutOff = IsCutOff(childEvent.FinishReason);
                            break;
                        case AgentRunEventType.RunFailed when childEvent.RunId == childRunId:
                        case AgentRunEventType.BudgetExceeded when childEvent.RunId == childRunId:
                        case AgentRunEventType.ContextLimitExceeded when childEvent.RunId == childRunId:
                            childStatus = AgentRunState.Failed;
                            childFailureMessage = childEvent.Message;
                            break;
                        case AgentRunEventType.RunCancelled when childEvent.RunId == childRunId:
                            childStatus = AgentRunState.Cancelled;
                            break;
                    }
                }

                string? pendingChildCallId = null;
                if (childStatus == AgentRunState.Failed)
                {
                    // A paused child ends its stream without a terminal event, so
                    // its stored state is the only signal of the pause.
                    var childRecord = await _runStore.GetAsync(childRunId, tenantId, cancellationToken);
                    if (childRecord is not null && AgentRunTransitions.IsPaused(childRecord.State))
                    {
                        childStatus = childRecord.State;
                        pendingChildCallId = childStatus == AgentRunState.WaitingForInput
                            ? childRecord.ToolCallCheckpoint?.UserQuestion?.CallId
                            : childRecord.ToolCallCheckpoint?.WaitingForApprovalCallId;
                    }
                    else if (childRecord?.State == AgentRunState.Capped)
                    {
                        childStatus = AgentRunState.Capped;
                    }
                }

                if (AgentRunTransitions.IsPaused(childStatus))
                {
                    var waitingFor = childStatus == AgentRunState.WaitingForInput ? "an answer to" : "approval of";
                    // The child has not finished, so this run cannot have its answer yet. The child waits until it is
                    // resumed or cancelled on its own run, and the caller pauses this run until then.
                    DebugLog(
                        "Delegated child paused. ParentRunId={ParentRunId} ChildRunId={ChildRunId} PendingToolCallId={PendingToolCallId} TargetAgent={TargetAgentName}",
                        runId.Value,
                        childRunId.Value,
                        pendingChildCallId,
                        targetAgentName);

                    var waitingReport =
                        $"Delegation to agent '{targetAgentName}' is waiting for {waitingFor} tool call '{pendingChildCallId}' in child run {childRunId.Value}. The result is not available yet.";
                    var waitingEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                        $"Delegation to agent '{targetAgentId.Value}' is waiting for {(childStatus == AgentRunState.WaitingForInput ? "the user's answer" : "approval")}.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId,
                            targetAgentId = targetAgentId.Value,
                            targetAgentName,
                            toolName = $"delegate_to_{targetAgentName}",
                            childRunId = childRunId.Value,
                            pendingToolCallId = pendingChildCallId,
                            status = childStatus.ToString(),
                            isError = true
                        }
                    };
                    waitingEvent = await PublishEventAsync(waitingEvent, context, cancellationToken);
                    await eventWriter.WriteAsync(waitingEvent, cancellationToken);

                    return new DelegationOutcome(targetAgentId, childRunId, childStatus, waitingReport);
                }

                var answer = answerText.ToString();
                if (childStatus == AgentRunState.Completed && string.IsNullOrWhiteSpace(answer))
                {
                    childStatus = AgentRunState.Failed;
                    answer = $"Delegated agent '{targetAgentName}' completed without returning a response. The requested work has not been confirmed.";
                }
                else if (childStatus is AgentRunState.Failed or AgentRunState.Capped && string.IsNullOrWhiteSpace(answer))
                {
                    answer = string.IsNullOrWhiteSpace(childFailureMessage)
                        ? $"Delegated agent '{targetAgentName}' failed without returning a response. The requested work has not been confirmed."
                        : $"Delegated agent '{targetAgentName}' failed: {childFailureMessage}";
                }
                childCutOff &= childStatus == AgentRunState.Completed;
                if (childCutOff) answer += CutOffAnswerNote;
                var outcome = new DelegationOutcome(targetAgentId, childRunId, childStatus, answer);

                DebugLog(
                    "Delegated child finished. ParentRunId={ParentRunId} ChildRunId={ChildRunId} TargetAgent={TargetAgentName} Status={Status} ChildEvents={ChildEvents} ProjectedEvents={ProjectedEvents} AnswerCharacters={AnswerCharacters}",
                    runId.Value,
                    childRunId.Value,
                    targetAgentName,
                    childStatus,
                    childEventCount,
                    projectedEventCount,
                    answer.Length);

                var completedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                    $"Delegation to agent '{targetAgentName}' {(outcome.IsError ? "failed" : "completed")}.", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        childRunId = childRunId.Value,
                        continuesRunId,
                        status = childStatus.ToString(),
                        isError = outcome.IsError,
                        cutOff = childCutOff
                    }
                };
                completedEvent = await PublishEventAsync(completedEvent, context, cancellationToken);
                await eventWriter.WriteAsync(completedEvent, cancellationToken);

                return outcome;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The child failed while it ran or while its events were forwarded. The parent gets an error result
                // for this call; the detail goes to the log and to the child's own failure event, not to the model.
                // A refusal or a provider failure of the child is a Warning without a stack; only an unexpected fault is an Error. This line
                // is always written (it ties the child to its parent), also when the child already logged the exception once.
                if (IsOperationalFailure(ex))
                {
                    _logger?.LogWarning(
                        "Delegated child {ChildRunId} of run {RunId} failed. Category={Category} Reason={Reason}",
                        childRunId.Value,
                        runId.Value,
                        ex is LariException lariFailure ? lariFailure.Category.ToString() : ex.GetType().Name,
                        ex.Message);
                }
                else
                {
                    ErrorLog(ex, "Delegated child {ChildRunId} of run {RunId} failed.", childRunId.Value, runId.Value);
                }
                await FinishAsync(
                    childRunId, tenantId, AgentRunState.Failed, AgentRunEventType.RunFailed, ex.Message, ex.Message,
                    error: AgentRunError.FromException(ex));

                var failedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                    $"Delegation to agent '{targetAgentName}' failed.", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        childRunId = childRunId.Value,
                        status = nameof(AgentRunState.Failed),
                        isError = true
                    }
                };
                failedEvent = await PublishEventAsync(failedEvent, context, cancellationToken);
                await eventWriter.WriteAsync(failedEvent, cancellationToken);

                return new DelegationOutcome(targetAgentId, childRunId, AgentRunState.Failed, "Delegation failed.");
            }
        }
        finally
        {
            if (completeWriter) eventWriter.TryComplete();
        }
    }
}
