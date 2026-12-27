using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

// Delegating to a copy of the agent and continuing a finished child.
public sealed partial class InMemoryAgentRuntime
{
    /// <summary>How a child differs from a plain delegation: the model and effort of a copy, or the run it carries on from.</summary>
    private sealed record DelegationOptions(
        string? ChatClientName = null,
        string? ModelId = null,
        ReasoningEffort? Effort = null,
        AgentRun? Continues = null);

    /// <summary>The target and options of one delegation call, or why it cannot be made.</summary>
    private sealed record DelegationBinding(DelegateAIFunction Function, DelegationOptions? Options = null, string? Refusal = null);

    private static string StringArgument(FunctionCallContent call, string name)
        => call.Arguments is not null && call.Arguments.TryGetValue(name, out var value) && value is not null
            ? value.ToString() ?? string.Empty
            : string.Empty;

    private async ValueTask<DelegationBinding> BindDelegationAsync(
        DelegateAIFunction function,
        IEnumerable<DelegateAIFunction> offered,
        AgentDefinition agent,
        AgentRunId runId,
        string tenantId,
        FunctionCallContent call,
        CancellationToken cancellationToken)
    {
        if (function.Name == DelegateAIFunction.SelfName && function.TargetAgentId == agent.Id)
        {
            var model = StringArgument(call, "model");
            if (model.Length > 0 && !agent.SelfDelegationModels.Contains(model, StringComparer.Ordinal))
            {
                return new DelegationBinding(function, Refusal: $"Delegation rejected: model '{model}' is not allowed for a copy of this agent.");
            }

            return new DelegationBinding(function, new DelegationOptions(
                agent.ChatClientName,
                model.Length > 0 ? model : agent.ModelId,
                CopyEffort(agent.ReasoningEffort, StringArgument(call, "effort"))));
        }

        if (function.Name != DelegateAIFunction.ContinueName || function.TargetAgentId != agent.Id)
        {
            return new DelegationBinding(function);
        }

        // Only a child this run started itself can be continued, and only while its agent is still a permitted target.
        var previous = Guid.TryParse(StringArgument(call, "childRunId"), out var id)
            ? await _runStore.GetAsync(new AgentRunId(id), tenantId, cancellationToken)
            : null;
        if (previous is null || previous.ParentRunId != runId)
        {
            return new DelegationBinding(function, Refusal: "Delegation rejected: that childRunId is not a child of this run.");
        }

        if (!AgentRunTransitions.IsTerminal(previous.State) || string.IsNullOrEmpty(previous.ToolCallCheckpoint?.TranscriptJson))
        {
            return new DelegationBinding(function, Refusal: "Delegation rejected: that child cannot be continued; delegate the task again.");
        }

        var target = previous.AgentId == agent.Id
            ? DelegateAIFunction.ForSelf(agent.Id, agent.Name, agent.SelfDelegationModels)
            : offered.FirstOrDefault(candidate => candidate.TargetAgentId == previous.AgentId && candidate.TargetAgentId != agent.Id);
        return target is null
            ? new DelegationBinding(function, Refusal: "Delegation rejected: the agent of that child is no longer a delegation target.")
            : new DelegationBinding(target, new DelegationOptions(
                previous.ResolvedChatClientName,
                previous.ResolvedModelId,
                previous.ToolCallCheckpoint.ReasoningEffortOverride,
                previous));
    }

    /// <summary>The requested effort, never above the caller's (medium when the caller sets none).</summary>
    private static ReasoningEffort? CopyEffort(ReasoningEffort? own, string requested)
    {
        if (!Enum.TryParse<ReasoningEffort>(requested, ignoreCase: true, out var effort) || !Enum.IsDefined(effort))
        {
            return own;
        }

        var ceiling = own ?? ReasoningEffort.Medium;
        return effort < ceiling ? effort : ceiling;
    }

    private async ValueTask<List<ChatMessage>> ReadContinuedTranscriptAsync(
        AgentRunId previousRunId,
        AgentRunRequest request,
        CancellationToken cancellationToken)
    {
        var previous = await _runStore.GetAsync(previousRunId, request.TenantId, cancellationToken);
        if (previous is null
            || request.ParentRunId is null
            || previous.ParentRunId != request.ParentRunId
            || previous.AgentId != request.AgentId
            || !string.Equals(previous.UserId, request.UserId, StringComparison.Ordinal)
            || ReadPausedTranscript(previous.ToolCallCheckpoint?.TranscriptJson) is not { } transcript)
        {
            throw new InvalidOperationException($"Run '{previousRunId.Value}' cannot be continued.");
        }

        if (request.ContinuesFromSequence is not { } sequence) return [.. transcript];

        var events = _runEventStore is null
            ? []
            : await _runEventStore.GetByRunAsync(request.TenantId, previousRunId, 0, cancellationToken);
        return Lari.AI.Runtime.Runs.Application.RunForkPlan.CutTranscript([.. transcript], events, previousRunId, sequence)
            ?? throw new InvalidOperationException($"Run '{previousRunId.Value}' cannot be continued from step {sequence}.");
    }

    /// <summary>Keeps the transcript of an ended child so it can be continued. A transcript over the limit is not kept.</summary>
    private async ValueTask RetainTranscriptAsync(AgentRunId runId, IReadOnlyList<ChatMessage> messages, ReasoningEffort? effort)
    {
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(WithoutImages(messages), TranscriptJsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(json) > _runtimeLimits.MaxPausedTranscriptBytes)
            {
                return;
            }

            await _runStore.SetToolCallCheckpointAsync(
                runId,
                new ToolCallCheckpoint([], [], CreatedAt: DateTimeOffset.UtcNow, TranscriptJson: json) { ReasoningEffortOverride = effort },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The run already ended; without the transcript it only cannot be continued.
            _logger?.LogWarning(ex, "Could not keep the transcript of run {RunId}.", runId.Value);
        }
    }
}
