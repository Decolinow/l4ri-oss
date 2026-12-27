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

// The tools a CLI agent calls back into the runtime.
public sealed partial class InMemoryAgentRuntime
{
    private sealed record BridgedCall(string CallId, string ToolName, string Text, bool IsError, string ArgumentsJson = "{}");

    /// <summary>
    /// Lets an external CLI call the agent's own read-only tools through the same descriptor resolution,
    /// exposure policy, authorization, idempotency and timeout as a model-driven call. Eligibility is
    /// re-evaluated on every call, so a tool disabled mid-attempt is refused.
    /// </summary>
    private sealed class AttemptToolGateway(
        InMemoryAgentRuntime runtime,
        AgentDefinition agent,
        AgentRunId runId,
        string tenantId,
        string userId,
        string sessionId,
        IReadOnlyList<string>? permissionCeiling,
        int maxCalls,
        AgentExecutionUsage usage,
        RunSequencer seq) : IAgentToolGateway, ICliToolCallObserver, ICliWorkspaceAccess
    {
        public const string DelegateToolName = "delegate_to_agent";
        private const int MaxDelegationTaskCharacters = 8000;

        private int _calls;
        private int _delegations;
        private int _refused;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _callsByTool = new(StringComparer.OrdinalIgnoreCase);

        // The profile's limit can never lift the runtime's own cap on child agents.
        private int EffectiveLimit => Math.Min(usage.DelegationLimit, (DelegationContext?.Limits ?? runtime._runtimeLimits).MaxChildAgents);

        public System.Collections.Concurrent.ConcurrentQueue<BridgedCall> Calls { get; } = new();

        // The workspace gateway handles its own operations; through these two members they still count against the run's
        // tool-call limit and are published like any other bridged call.
        public bool TryAdmit() => Interlocked.Increment(ref _calls) <= maxCalls;

        public void Record(string callId, string toolName, string summary, bool isError) =>
            Calls.Enqueue(new BridgedCall(callId, toolName, summary, isError));

        // The same authorization as a tool call, read on every call so that a revoked permission applies to a running attempt.
        public async ValueTask<bool> CanUseAsync(ToolDescriptor tool, CancellationToken cancellationToken)
        {
            var context = new ToolInvocationContext("cli-workspace", tool.Name, "{}", runId, tenantId)
            {
                UserId = userId,
                SessionId = sessionId,
                WorkspaceSessionId = DelegationContext?.Request.WorkspaceSessionId,
                PermissionCeiling = permissionCeiling
            };
            return (await runtime._authorizationService.AuthorizeToolAsync(tool, context, cancellationToken)).IsAllowed;
        }

        /// <summary>Run events produced by delegated children, emitted by the drain in order with the bridged calls.</summary>
        public Channel<AgentRunEvent> Events { get; } = Channel.CreateUnbounded<AgentRunEvent>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>Closes the event channel once the attempt has ended and the last events were drained.</summary>
        public void CompleteEvents() => Events.Writer.TryComplete();

        private Task<IReadOnlyList<AgentDefinition>>? _targets;

        /// <summary>
        /// The delegation targets for this attempt, resolved once and shared by listing and delegating. The caller's permission
        /// check is part of the resolution, so a permission change in the middle of an attempt is not seen. A resolution that
        /// failed or was cancelled is forgotten, so the next call tries again.
        /// </summary>
        private async ValueTask<IReadOnlyList<AgentDefinition>> GetTargetsAsync(CancellationToken cancellationToken)
        {
            var task = _targets ??= runtime.ResolveDelegationTargetsAsync(agent, tenantId, userId, cancellationToken, DelegationContext?.Request.BrandId).AsTask();
            try
            {
                return await task;
            }
            catch
            {
                if (ReferenceEquals(_targets, task) && (task.IsFaulted || task.IsCanceled)) _targets = null;
                throw;
            }
        }

        /// <summary>The attempt's context (identity, delegation chain, depth); set once the gateway is attached to it.</summary>
        public AgentExecutionContext? DelegationContext { get; set; }

        /// <summary>The run's span, the parent of the delegation spans of a CLI attempt (bridge calls arrive outside the run's context).</summary>
        public System.Diagnostics.Activity? RunActivity { get; set; }

        public async ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken)
        {
            var eligible = (await ListHostToolsAsync(cancellationToken)).ToList();
            if (EffectiveLimit > 0 && DelegationContext is not null)
            {
                var targets = await GetTargetsAsync(cancellationToken);
                if (targets.Count > 0)
                {
                    ToolParameterDescriptor[] delegateParameters =
                        [new ToolParameterDescriptor("agent", "The name or id of one of the available agents.", "string", true),
                         new ToolParameterDescriptor("task", "The complete task for that agent; it does not see this conversation.", "string", true)];
                    eligible.Add(new ToolDescriptor(
                        DelegateToolName,
                        "Hands one self-contained task to a specialist agent and returns its answer. Available agents: "
                            + string.Join("; ", targets.Select(t => $"{t.Name} ({t.Id.Value:N})")) + ".",
                        delegateParameters)
                    {
                        Annotation = "Delegating to ${agent}",
                        InputSchemaJson = ToolSchemaFromParameters.Build(delegateParameters)
                    });
                }
            }
            return eligible;
        }

        internal async ValueTask<IReadOnlyList<ToolDescriptor>> ListHostToolsAsync(CancellationToken cancellationToken)
        {
            var eligible = new List<ToolDescriptor>();
            if (runtime._toolRegistry is null) return eligible;
            var names = agent.Tools.Select(tool => tool.Name).ToList();
            // The same rule as the model loop: an agent with knowledge collections can search them, whether or not the tools were declared.
            if (agent.KnowledgeBases.Count > 0)
            {
                names.Add(KnowledgeSearchToolName);
                names.Add(KnowledgeDocumentToolName);
            }

            if (agent.SkillBindings.Count > 0)
            {
                // Same progressive disclosure as the model loop: the skill tools first, and a skill's own tools only once it was read in
                // this run or earlier in the conversation. A binding's override can narrow a skill, never widen it.
                names.Add(SkillTools.SearchSkillsToolName);
                names.Add(SkillTools.ReadSkillToolName);
                var active = await runtime.ResolveActiveSkillsAsync(agent, runId, sessionId, userId, tenantId, cancellationToken);
                names.AddRange(active.SelectMany(skill => skill.GrantedTools));
            }

            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // A CLI attempt cannot wait for the user's answer.
                if (string.Equals(name, UserQuestionTool.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var descriptor = await runtime.ResolveToolDescriptorAsync(agent, name, tenantId, cancellationToken);
                if (descriptor is null) continue;
                // Only calls that need no human decision and have no effect beyond reading.
                if (descriptor.Risk != ToolRisk.ReadOnly || descriptor.EffectiveRequiresApproval) continue;
                if (!await runtime.ShouldExposeToolAsync(agent, descriptor, tenantId, userId, cancellationToken)) continue;
                eligible.Add(descriptor);
            }
            return eligible;
        }

        private async ValueTask<AgentToolCallOutcome> DelegateAsync(string callId, string argumentsJson, CancellationToken cancellationToken)
        {
            AgentToolCallOutcome Record(string text, bool isError)
            {
                Calls.Enqueue(new BridgedCall(callId, DelegateToolName, text, isError, argumentsJson));
                return new AgentToolCallOutcome(callId, DelegateToolName, text, isError);
            }

            var limit = EffectiveLimit;
            var context = DelegationContext;
            if (limit <= 0 || context is null) return Record("Delegation is not available for this run.", true);

            // A refused request (bad arguments, unknown target) does not use the attempt's delegation budget,
            // but a loop of them is stopped.
            AgentToolCallOutcome Refuse(string text)
                => Interlocked.Increment(ref _refused) > limit * 3 + 3
                    ? Record("Too many refused delegation requests.", true)
                    : Record(text, true);

            if (DescribeMalformedArguments(argumentsJson) is { } malformed)
                return Refuse($"Tool arguments are not a JSON object: {malformed}");

            string? agentArgument = null, task = null;
            using (var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson))
            {
                if (document.RootElement.TryGetProperty("agent", out var a) && a.ValueKind == JsonValueKind.String) agentArgument = a.GetString();
                if (document.RootElement.TryGetProperty("task", out var t) && t.ValueKind == JsonValueKind.String) task = t.GetString();
            }
            if (string.IsNullOrWhiteSpace(agentArgument) || string.IsNullOrWhiteSpace(task))
                return Refuse("Both 'agent' and 'task' are required.");
            if (task.Length > MaxDelegationTaskCharacters)
                return Refuse($"The task is longer than {MaxDelegationTaskCharacters} characters.");

            // Same edges, tenant and permission checks as the model loop; the CLI cannot name an agent outside them.
            var targets = await GetTargetsAsync(cancellationToken);
            var matches = targets.Where(candidate =>
                string.Equals(candidate.Name, agentArgument, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Id.Value.ToString("N"), agentArgument, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Id.Value.ToString(), agentArgument, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) return Refuse($"'{agentArgument}' is not an agent this run may delegate to.");
            if (matches.Count > 1) return Refuse($"'{agentArgument}' matches more than one agent; use its id.");
            var target = matches[0];

            if (Interlocked.Increment(ref _delegations) > limit)
                return Record($"The delegation limit for this attempt ({limit}) was reached.", true);

            try
            {
                var outcome = await runtime.ExecuteDelegationAsync(
                    context, seq, runId, tenantId, userId, target.Id, target.Name, callId, task, Events.Writer, cancellationToken,
                    completeWriter: false, parentActivity: RunActivity);
                if (outcome.IsPending)
                {
                    // An attempt cannot wait for a person. With a chat session it ends and the run waits for the child, which
                    // keeps its own pending approval; the run continues with a new attempt when the child has finished.
                    if (!string.IsNullOrEmpty(sessionId))
                    {
                        usage.RequestDelegationPause(callId, outcome.ChildRunId, target.Name);
                        return Record("The delegated agent needs a human approval. This attempt ends here and the run continues when it is decided.", true);
                    }

                    // Without a session there is no conversation a later attempt could continue, so the child is cancelled
                    // instead of staying paused and tracked for nobody.
                    try
                    {
                        await runtime.CancelWaitingRunAsync(outcome.ChildRunId, tenantId, CancellationToken.None);
                    }
                    catch (InvalidOperationException)
                    {
                        // Already resumed, cancelled or gone: nothing left to cancel.
                    }

                    return Record("The delegated agent needs a human approval, which a run without a chat session cannot wait for, so it was cancelled.", true);
                }
                return Record(outcome.Answer, outcome.IsError);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Record("The delegation failed.", true);
            }
        }

        public async ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken)
        {
            var callId = "bridge-" + Guid.NewGuid().ToString("N");
            if (string.Equals(toolName, DelegateToolName, StringComparison.Ordinal))
                return await DelegateAsync(callId, argumentsJson, cancellationToken);
            AgentToolCallOutcome Record(string text, bool isError)
            {
                Calls.Enqueue(new BridgedCall(callId, toolName, text, isError, argumentsJson));
                return new AgentToolCallOutcome(callId, toolName, text, isError);
            }

            if (Interlocked.Increment(ref _calls) > maxCalls)
                return Record("The tool call limit for this run was reached.", true);
            if (DescribeMalformedArguments(argumentsJson) is { } malformed)
                return Record($"Tool arguments are not a JSON object: {malformed}", true);
            var eligible = await ListHostToolsAsync(cancellationToken);
            if (!eligible.Any(tool => string.Equals(tool.Name, toolName, StringComparison.OrdinalIgnoreCase)))
                return Record($"Tool '{toolName}' is not available for this run.", true);

            if (agent.FindToolLimit(toolName)?.MaxCalls is { } maxToolUses
                && _callsByTool.AddOrUpdate(toolName, 1, static (_, used) => used + 1) > maxToolUses)
            {
                return Record($"'{toolName}' may be called {maxToolUses} time(s) in one run of this agent.", true);
            }

            var context = new ToolInvocationContext(callId, toolName, argumentsJson, runId, tenantId)
            {
                UserId = userId,
                SessionId = sessionId,
                // A delegated attempt has no session: what a tool starts belongs to the root's conversation.
                WorkspaceSessionId = DelegationContext?.Request.WorkspaceSessionId,
                RootRunId = DelegationContext?.Request.RootRunId,
                PermissionCeiling = permissionCeiling,
                BrandId = DelegationContext?.Request.BrandId,
                ChannelId = DelegationContext?.Request.ChannelId,
                InputOrigin = DelegationContext?.Request.InputOrigin ?? Core.Voice.Domain.InputOrigin.Typed
            };
            var prepared = await runtime._toolPipeline.PrepareAsync(
                new ToolCallRequest(context, ToolCallOrigin.CliBridge)
                {
                    Agent = agent,
                    VisibleToolNames = eligible.Select(tool => tool.Name).ToArray(),
                    MaxInlineCharacters = runtime._contextOptions.MaxToolResponseCharacters,
                    TurnTimeLimit = ToolTimeLimit(agent, toolName, DelegationContext?.Limits ?? runtime._runtimeLimits)
                },
                cancellationToken);
            if (prepared.Descriptor is { ExecutionMode: ToolExecutionMode.Background })
            {
                // The CLI waits for the result of the call and has no way to read an action later.
                return Record(BackgroundToolNotAvailable(callId, toolName, "an external CLI agent").Response, true);
            }

            var outcome = await runtime._toolPipeline.InvokeAsync(prepared, cancellationToken);
            if (outcome.Status == ToolCallStatus.Failed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The detail stays in the host; the CLI only learns that the tool failed, or that it took too long.
                return Record(outcome.Result.ErrorCode == ToolErrorCodes.Timeout ? outcome.Result.Response : $"Tool '{toolName}' failed.", true);
            }

            return Record(outcome.Result.Response, outcome.Result.IsError);
        }
    }

    private async IAsyncEnumerable<AgentRunEvent> DrainBridgedCallsAsync(
        AttemptToolGateway? gateway,
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        AgentExecutionContext context,
        List<RetrievedCitation> retrieved,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (gateway is null) yield break;
        // Events of delegated children were already published when they were produced; they carry lower sequence numbers
        // than the call that started them, so they go first.
        while (gateway.Events.Reader.TryRead(out var childEvent))
            yield return childEvent;
        while (gateway.Calls.TryDequeue(out var call))
        {
            var requested = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallRequested,
                $"CLI requested tool '{call.ToolName}' ({call.CallId}).", tenantId)
                with
            {
                // The same call id as the completed event, so a consumer pairs them; never the arguments.
                Data = new { toolCallId = call.CallId, toolName = call.ToolName }
            };
            yield return await PublishEventAsync(requested, context, cancellationToken);
            LariDiagnostics.RecordCliBridgeCall(call.IsError);
            var completed = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                $"Tool '{call.ToolName}' ({call.CallId}) completed.", tenantId)
                with
            {
                Data = new { toolCallId = call.CallId, toolName = call.ToolName, result = call.Text, isError = call.IsError }
            };
            yield return await PublishEventAsync(completed, context, cancellationToken);

            if (!call.IsError
                && await CreateCitationEventAsync(runId, seq, tenantId, call.CallId, call.ToolName, call.Text, retrieved) is { } cited)
            {
                yield return await PublishEventAsync(cited, context, cancellationToken);
            }

            if (!call.IsError)
            {
                IDictionary<string, object?>? arguments = null;
                try { arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.ArgumentsJson); }
                catch (JsonException) { }
                var skillEvent = await CreateSkillEventAsync(
                    runId, seq, context.Agent, tenantId, call.ToolName, arguments, call.Text, cancellationToken);
                if (skillEvent is not null)
                    yield return await PublishEventAsync(skillEvent, context, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The <see cref="AgentRunEventType.CitationsRecorded"/> event of a successful retrieval tool call, built from the result
    /// the tool itself returned; <c>null</c> for any other tool or when nothing was retrieved.
    /// </summary>
    private async ValueTask<AgentRunEvent?> CreateCitationEventAsync(
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        string callId,
        string toolName,
        string? result,
        List<RetrievedCitation> retrieved)
    {
        var citations = toolName == RetrievalCitationParser.ToolName ? RetrievalCitationParser.Parse(result ?? string.Empty)
            : toolName == RetrievalCitationParser.DocumentSearchToolName ? RetrievalCitationParser.ParseDocumentSearch(result ?? string.Empty)
            : null;
        if (citations is not { Count: > 0 })
        {
            return null;
        }

        retrieved.AddRange(citations);
        return CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.CitationsRecorded,
            $"Recorded {citations.Count} citation(s) from '{toolName}' ({callId}).", tenantId)
            with
        {
            Data = new
            {
                toolCallId = callId,
                toolName,
                citations = citations.Select(SourceData).ToArray()
            }
        };
    }

    /// <summary>
    /// Why the argument string cannot be used, or <c>null</c> when it can. An empty string is
    /// legitimate — a tool with no parameters is called with nothing — so only a non-empty value
    /// that fails to parse as a JSON object is a problem.
    /// </summary>
    private static string? DescribeMalformedArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? null
                : $"expected an object, got {document.RootElement.ValueKind}.";
        }
        catch (JsonException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>
    /// Diagnostic counters for the token-estimation work done by the model
    /// loop: list-level count calls and the messages they covered. Read by the
    /// context-budget tests; they do not affect runtime behavior.
    /// </summary>
    internal long TokenCountCalls => Interlocked.Read(ref _tokenCountCalls);

    internal long TokenCountedMessages => Interlocked.Read(ref _tokenCountedMessages);

    private long _tokenCountCalls;
    private long _tokenCountedMessages;

    private void RecordTokenCountWork(int messageCount)
    {
        Interlocked.Increment(ref _tokenCountCalls);
        Interlocked.Add(ref _tokenCountedMessages, messageCount);
    }
}
