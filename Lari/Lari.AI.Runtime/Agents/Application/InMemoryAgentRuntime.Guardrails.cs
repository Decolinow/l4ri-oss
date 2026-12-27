using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

// The guardrail checks of a run: the input, what the model writes (answers and summaries), the answers a person gives to its questions,
// the arguments its events show and the memory it is given. Tool calls and tool results are checked by the tool pipeline.
public sealed partial class InMemoryAgentRuntime
{
    private const string GuardrailBlockedReason = "guardrail_blocked";

    private readonly IGuardrailEvaluator? _guardrails;

    private readonly RunChannelMarks _runChannels;

    // The channel a run was asked from: what the request names, else what its record keeps, else that of the run that delegated it.
    private async ValueTask<string?> ChannelOfRunAsync(AgentRunRequest request, Guid runId, CancellationToken cancellationToken)
    {
        var channel = request.Channel
            ?? _runChannels.ChannelOf(runId)
            ?? (await _runStore.GetAsync(new AgentRunId(runId), request.TenantId, cancellationToken))?.Channel;
        if (channel is null && request.ParentRunId is { } parent)
        {
            channel = _runChannels.ChannelOf(parent.Value)
                ?? (await _runStore.GetAsync(parent, request.TenantId, cancellationToken))?.Channel;
        }

        _runChannels.Carry(runId, channel);
        return channel;
    }

    private async ValueTask<(AgentRunRequest Request, string[] BlockedCodes)> GuardInputAsync(
        AgentRunRequest request, AgentDefinition agent, AgentRunId runId, CancellationToken cancellationToken)
    {
        if (_guardrails is null)
        {
            return (request, []);
        }

        var decision = await _guardrails.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.Input, request.Input, request.TenantId)
            {
                AgentId = agent.Id.Value.ToString(),
                UserId = request.UserId,
                RunId = runId.Value,
                Channel = await ChannelOfRunAsync(request, runId.Value, cancellationToken),
            },
            cancellationToken);
        if (decision.Withholds)
        {
            var codes = decision.ReasonCodes.ToArray();
            var notice = $"[withheld by a guardrail: {string.Join(", ", codes)}]";
            return (request with { Input = notice, InputPreviewSource = notice }, codes);
        }

        return decision.Verdict == GuardrailVerdict.Redact
            ? (request with { Input = decision.Content, InputPreviewSource = null }, [])
            : (request, []);
    }

    // An external backend streams and runs its tools on its own path, which nothing checks: with enforced output, tool calls or retrieved
    // content it does not run.
    private async ValueTask<bool> IsUnguardedBackendAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
        => _guardrails is not null
            && !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase)
            && await _guardrails.GetPolicyAsync(tenantId, agent.Id.Value.ToString(), cancellationToken) is var policy
            && (policy.Enforces(GuardrailStage.Output) || policy.Enforces(GuardrailStage.ToolCall)
                || policy.Enforces(GuardrailStage.RetrievedContent));

    /// <summary>The text to publish and keep, and the reason codes when it was withheld (the text is then a notice).</summary>
    private async ValueTask<(string Text, string[] Codes)> GuardOutputAsync(
        string text, AgentExecutionContext context, AgentRunId runId, CancellationToken cancellationToken)
    {
        if (_guardrails is null || text.Length == 0)
        {
            return (text, []);
        }

        var decision = await _guardrails.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.Output, text, context.Request.TenantId)
            {
                AgentId = context.Agent.Id.Value.ToString(),
                UserId = context.Request.UserId,
                RunId = runId.Value,
            },
            cancellationToken);
        if (!decision.Withholds)
        {
            return (decision.Content, []);
        }

        var codes = decision.ReasonCodes.ToArray();
        return ($"This answer was withheld by a guardrail ({string.Join(", ", codes)}).", codes);
    }

    /// <summary>A summary the model wrote, as it may be kept; null when it is withheld, so the history stays as it was.</summary>
    private async ValueTask<string?> GuardSummaryAsync(
        string? summary, string? tenantId, string? agentId, CancellationToken cancellationToken)
    {
        if (_guardrails is null || string.IsNullOrEmpty(summary) || string.IsNullOrEmpty(tenantId))
        {
            return summary;
        }

        var decision = await _guardrails.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.Output, summary, tenantId) { AgentId = agentId }, cancellationToken);
        return decision.Withholds ? null : decision.Content;
    }

    // What a person typed into a question of the agent is input. The chosen options are the model's own labels.
    private async ValueTask<UserQuestionResponse> GuardAnswersAsync(
        AgentRun run, UserQuestionResponse response, CancellationToken cancellationToken)
    {
        if (_guardrails is null || response.Answers.Count == 0)
        {
            return response;
        }

        var answers = new List<UserQuestionAnswer>(response.Answers.Count);
        foreach (var answer in response.Answers)
        {
            if (string.IsNullOrEmpty(answer.Other))
            {
                answers.Add(answer);
                continue;
            }

            var decision = await _guardrails.EvaluateAsync(
                new GuardrailRequest(GuardrailStage.Input, answer.Other, run.TenantId)
                {
                    AgentId = run.AgentId.Value.ToString(),
                    UserId = run.UserId,
                    RunId = run.Id.Value,
                    Channel = run.Channel,
                },
                cancellationToken);
            if (decision.Withholds)
            {
                throw new UserQuestionAnswerException(
                    [$"The answer was withheld by a guardrail ({string.Join(", ", decision.ReasonCodes)}). Write it another way."]);
            }

            answers.Add(answer with { Other = decision.Content });
        }

        return response with { Answers = answers };
    }

    // An event shows the arguments of a tool call only as the tool-call check lets them be seen: redacted, or not at all when blocked.
    private async ValueTask<AgentRunEvent> GuardEventArgumentsAsync(
        AgentRunEvent runEvent, AgentExecutionContext context, CancellationToken cancellationToken)
    {
        if (_guardrails is null
            || runEvent.Data is null
            || runEvent.Type is AgentRunEventType.OutputDeltaProduced or AgentRunEventType.ReasoningDeltaProduced
            || (await _guardrails.GetPolicyAsync(context.Request.TenantId, context.Agent.Id.Value.ToString(), cancellationToken))
                .Mode == GuardrailMode.Off
            || JsonSerializer.SerializeToNode(runEvent.Data) is not JsonObject data
            || data["arguments"] is not { } arguments)
        {
            return runEvent;
        }

        // A string argument set is checked as the text it is.
        var text = arguments is JsonValue value && value.TryGetValue<string>(out var raw) ? raw : arguments.ToJsonString();
        var decision = await _guardrails.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.ToolCall, text, context.Request.TenantId)
            {
                AgentId = context.Agent.Id.Value.ToString(),
                UserId = context.Request.UserId,
                RunId = context.RunId.Value,
                ToolName = data["toolName"]?.GetValue<string>(),
            },
            cancellationToken);
        if (decision.Verdict != GuardrailVerdict.Block && string.Equals(decision.Content, text, StringComparison.Ordinal))
        {
            return runEvent;
        }

        var shown = decision.Verdict == GuardrailVerdict.Block ? null : TryParseObject(decision.Content);
        data["arguments"] = shown ?? new JsonObject { ["withheld"] = $"guardrail: {string.Join(", ", decision.ReasonCodes)}" };
        if (data.ContainsKey("argumentsSummary"))
        {
            data["argumentsSummary"] = SensitiveText.SummarizeArguments(data["arguments"]!.ToJsonString());
        }

        if (data.ContainsKey("annotationText"))
        {
            data["annotationText"] = data["annotation"]?.DeepClone();
        }

        return runEvent with { Data = data };

        // A replacement can fall across the JSON syntax: what no longer parses is not shown.
        static JsonObject? TryParseObject(string json)
        {
            try
            {
                return JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private async ValueTask<ChatMessage?> GuardRecalledAsync(
        ChatMessage? memory, AgentExecutionContext context, AgentRunId runId, CancellationToken cancellationToken)
    {
        if (_guardrails is null || memory is null)
        {
            return memory;
        }

        var decision = await _guardrails.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.RetrievedContent, memory.Text, context.Request.TenantId)
            {
                AgentId = context.Agent.Id.Value.ToString(),
                UserId = context.Request.UserId,
                RunId = runId.Value,
            },
            cancellationToken);
        if (decision.Withholds)
        {
            return null;
        }

        return decision.Verdict == GuardrailVerdict.Redact
            ? new ChatMessage(memory.Role, decision.Content) { AdditionalProperties = memory.AdditionalProperties }
            : memory;
    }
}
