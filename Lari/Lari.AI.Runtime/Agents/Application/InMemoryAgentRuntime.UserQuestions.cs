using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

public sealed partial class InMemoryAgentRuntime
{
    private const string SupersededReason = "question_superseded";

    /// <inheritdoc />
    public Task AnswerUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        IReadOnlyList<UserQuestionAnswer> answers,
        CancellationToken cancellationToken = default)
        => RespondToUserQuestionAsync(
            runId,
            tenantId,
            toolCallId,
            pending => new UserQuestionResponse(UserQuestionStatus.Answered, UserQuestionRules.Validate(pending.Questions, answers)),
            cancellationToken);

    /// <inheritdoc />
    public Task DismissUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        CancellationToken cancellationToken = default)
        => RespondToUserQuestionAsync(
            runId,
            tenantId,
            toolCallId,
            _ => new UserQuestionResponse(UserQuestionStatus.Dismissed, []),
            cancellationToken);

    /// <inheritdoc />
    public Task ExpireUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        CancellationToken cancellationToken = default)
        => RespondToUserQuestionAsync(
            runId,
            tenantId,
            toolCallId,
            _ => new UserQuestionResponse(UserQuestionStatus.Expired, []),
            cancellationToken);

    private async Task RespondToUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        Func<PendingUserQuestion, UserQuestionResponse> respond,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new ArgumentException("A tool call id is required.", nameof(toolCallId));
        }

        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run is not { State: AgentRunState.WaitingForInput, ToolCallCheckpoint.UserQuestion: { Response: null } pending }
            || !string.Equals(pending.CallId, toolCallId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Question '{toolCallId}' is not awaiting an answer.");
        }

        var response = respond(pending);
        if (response.Status != UserQuestionStatus.Expired && pending.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException($"Question '{toolCallId}' has expired.");
        }

        if (!HasResumableTranscript(run))
        {
            throw new InvalidOperationException($"Question '{toolCallId}' cannot be answered: the run has no saved session and no saved transcript.");
        }

        response = await GuardAnswersAsync(run, response, cancellationToken);
        if (!await _runStore.TryRecordUserQuestionResponseAsync(runId, tenantId, toolCallId, response, cancellationToken))
        {
            throw new InvalidOperationException($"Question '{toolCallId}' is not awaiting an answer.");
        }

        await PublishQuestionAnsweredAsync(run, toolCallId, response.Status);
    }

    /// <inheritdoc />
    public async Task<bool> SupersedeUserQuestionAsync(
        AgentRunId runId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        // The chain of runs that wait on each other, the root first and the one that asked last.
        var chain = new List<AgentRun>();
        var current = runId;
        while (chain.Count <= Math.Max(_runtimeLimits.MaxDelegationDepth, Lari.AI.Core.Identity.Configuration.TenantRunLimits.MaxDelegationDepthCeiling))
        {
            var run = await _runStore.GetAsync(current, tenantId, cancellationToken);
            if (run is not { State: AgentRunState.WaitingForInput, ToolCallCheckpoint: { } runCheckpoint })
            {
                break;
            }

            chain.Add(run);
            if (runCheckpoint.WaitingForDelegation is not { } wait)
            {
                break;
            }

            current = wait.ChildRunId;
        }

        if (chain.Count == 0 || chain[^1].ToolCallCheckpoint?.UserQuestion is not { Response: null } pending)
        {
            return false;
        }

        var asking = chain[^1];
        var response = new UserQuestionResponse(UserQuestionStatus.Dismissed, []);
        if (!await _runStore.TryRecordUserQuestionResponseAsync(asking.Id, tenantId, pending.CallId, response, cancellationToken))
        {
            return false;
        }

        // Recorded: what follows must happen even when the caller goes away. The root ends first, so no child hands a result to it.
        await PublishQuestionAnsweredAsync(asking, pending.CallId, response.Status);
        var result = UserQuestionRules.FormatResult(pending.Questions, response);
        foreach (var waiting in chain)
        {
            try
            {
                await _runStore.UpdateStateAsync(waiting.Id, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForInput);
            }
            catch (InvalidOperationException)
            {
                // A cancel or a resume took this run first; it ends it.
                continue;
            }

            if (waiting.Id == asking.Id
                && (await _runStore.GetAsync(waiting.Id, tenantId, CancellationToken.None))?.ToolCallCheckpoint is { } checkpoint)
            {
                // The call gets its result, so the session history tells the next turn that the question was dismissed.
                await _runStore.SetToolCallCheckpointAsync(
                    waiting.Id,
                    checkpoint with
                    {
                        CompletedCalls = [.. checkpoint.CompletedCalls, new ToolCallCheckpointResult(pending.CallId, UserQuestionTool.Name, result, IsError: false)]
                    },
                    CancellationToken.None);
                await PublishPausedRunEventAsync(
                    waiting,
                    AgentRunEventType.ToolCallCompleted,
                    $"Tool '{UserQuestionTool.Name}' ({pending.CallId}) completed.",
                    new { toolCallId = pending.CallId, toolName = UserQuestionTool.Name, result, isError = false });
            }

            var ended = await FinishAsync(
                waiting.Id,
                tenantId,
                AgentRunState.Cancelled,
                AgentRunEventType.RunCancelled,
                "Run stopped: a new message replaced the pending question.",
                "Question superseded by a new message",
                data: new { reason = SupersededReason });
            if (ended is not null)
            {
                await ProjectResumedChildEventAsync(waiting, ended, new RootProjection());
            }
        }

        return true;
    }

    private async Task PublishQuestionAnsweredAsync(AgentRun run, string toolCallId, UserQuestionStatus status)
    {
        var name = UserQuestionRules.StatusName(status);
        await PublishPausedRunEventAsync(
            run,
            AgentRunEventType.UserQuestionAnswered,
            $"Question {toolCallId} {name}.",
            new { toolCallId, status = name });
    }

    /// <summary>
    /// Publishes an event of a paused run, and on its root run's stream for a delegated child. Best effort: the checkpoint is the
    /// source of truth, so a failure is logged and changes nothing.
    /// </summary>
    private async Task PublishPausedRunEventAsync(AgentRun run, AgentRunEventType type, string message, object data)
    {
        try
        {
            var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, CancellationToken.None);
            if (agent is null)
            {
                return;
            }

            var seq = await SeqForAsync(run.Id, agent, run.TenantId, CancellationToken.None);
            var runEvent = CreateEvent(run.Id, await seq.NextAsync(), type, message, run.TenantId) with { Data = data };
            runEvent = await PublishEventAsync(runEvent, CreateStoredRunContext(run, agent), CancellationToken.None);
            await ProjectResumedChildEventAsync(run, runEvent, new RootProjection());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning("Could not publish {EventType} of run {RunId}: {ErrorType}.", type, run.Id.Value, exception.GetType().Name);
        }
    }

    /// <summary>Repeats the question of a run that is still waiting for its answer.</summary>
    private async IAsyncEnumerable<AgentRunEvent> RepeatUserQuestionAsync(
        AgentRun run,
        PendingUserQuestion pending,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");
        var seq = await SeqForAsync(run.Id, agent, run.TenantId, cancellationToken);
        var runEvent = CreateEvent(run.Id, await seq.NextAsync(), AgentRunEventType.UserQuestionAsked,
            "The agent is asking the user a question.", run.TenantId)
            with
        { Data = UserQuestionData(pending) };
        yield return await PublishEventAsync(runEvent, CreateStoredRunContext(run, agent), cancellationToken);
    }

    private static object UserQuestionData(PendingUserQuestion pending)
        => new
        {
            toolCallId = pending.CallId,
            questions = pending.Questions.Select(question => new
            {
                header = question.Header,
                question = question.Question,
                multiSelect = question.MultiSelect,
                options = question.Options.Select(option => new { label = option.Label, description = option.Description, preview = option.Preview }).ToArray()
            }).ToArray(),
            expiresAt = pending.ExpiresAt
        };

    /// <summary>
    /// A run that waits on a delegated child waits for whatever that child waits for, and counts the questions it asked. Walks up
    /// from a paused child and brings each run that waits on it in line.
    /// </summary>
    private async ValueTask AlignWaitingAncestorsAsync(AgentRun child)
    {
        var current = child;
        while (current.ParentRunId is { } parentRunId)
        {
            var parent = await _runStore.GetAsync(parentRunId, current.TenantId, CancellationToken.None);
            if (parent is not { ToolCallCheckpoint: { WaitingForDelegation: { } wait } checkpoint }
                || wait.ChildRunId != current.Id
                || !AgentRunTransitions.IsPaused(parent.State))
            {
                return;
            }

            if (current.ToolCallCheckpoint?.RootBudget is { } childBudget
                && checkpoint.RootBudget is { } parentBudget
                && childBudget.UserQuestions > parentBudget.UserQuestions)
            {
                checkpoint = checkpoint with { RootBudget = parentBudget with { UserQuestions = childBudget.UserQuestions } };
                await _runStore.SetToolCallCheckpointAsync(parentRunId, checkpoint, CancellationToken.None);
            }

            if (parent.State != current.State)
            {
                try
                {
                    await _runStore.UpdateStateAsync(parentRunId, current.State, CancellationToken.None, expectedFrom: parent.State);
                }
                catch (InvalidOperationException)
                {
                    return;
                }
            }

            current = parent with { State = current.State, ToolCallCheckpoint = checkpoint };
        }
    }

    /// <summary>
    /// Offers <c>ask_user_question</c> with its own schema when the run can be answered, and removes it otherwise, however the
    /// agent came to list it (its own tools or a skill).
    /// </summary>
    private static void ApplyUserQuestionTool(List<AIFunction> functions, bool offered)
    {
        var index = functions.FindIndex(function => string.Equals(function.Name, UserQuestionTool.Name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return;
        }

        if (offered)
        {
            functions[index] = new DescriptorAIFunction(UserQuestionTool.Descriptor);
        }
        else
        {
            functions.RemoveAt(index);
        }
    }
}
