using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;

namespace Lari.AI.Extensions.Web.Protocols;

/// <summary>Who calls: read from the authenticated principal only, never from the request body.</summary>
internal sealed record ProtocolCaller(ClaimsPrincipal User, string TenantId, string UserId);

/// <summary>A run as a protocol caller sees it. <see cref="Output"/> is null while the run has produced no answer.</summary>
internal sealed record ExposedRun(AgentRun Run, string? Output, string? PendingToolName);

/// <summary>A started run, or why it was not started. <see cref="Busy"/> marks a conversation that takes no message right now.</summary>
internal sealed record ExposedStart(ExposedRun? Run, string? Refusal, bool Busy = false);

/// <summary>
/// The conversation a run belongs to. <see cref="ContextId"/> null opens a new one; otherwise it must name a conversation this
/// protocol opened for the same tenant, user and agent.
/// </summary>
internal sealed record ExposedConversation(IChatSessionStore Sessions, string? ContextId);

/// <summary>A run as stored now with what its history holds after a sequence number: what a stream sends next.</summary>
internal sealed record ExposedProgress(ExposedRun Run, IReadOnlyList<string> Deltas, long LastSequence, bool CompletionStored);

/// <summary>The outcome of a cancellation request.</summary>
internal enum ExposedCancel
{
    Cancelled,
    Requested,
    NotCancelable
}

/// <summary>
/// The one way the protocol endpoints reach the runtime. It starts runs as the runs controller does (agent access policy, input
/// guardrails, the caller's permission ceiling, the orchestrator), so budgets, tool authorization and approvals apply unchanged.
/// It has no way to approve a call.
/// </summary>
internal sealed class ExposedAgentRuns(
    IAgentRunOrchestrator orchestrator,
    IAgentRegistry agents,
    IRunStore runs,
    IRunEventBus eventBus,
    IAgentRunEventStore events,
    IAgentRuntime runtime,
    IRunCancellationStore cancellations,
    ILogger logger,
    IDistributedLockService? locks,
    RunDrainTracker? drain,
    IGuardrailEvaluator? guardrails,
    Func<AgentProtocolOptions> options)
{
    public const int MaxMessageCharacters = 32_000;

    /// <summary>How many of the newest runs of an agent a task listing reads.</summary>
    public const int MaxListedRuns = 1_000;

    /// <summary>Marks a conversation as opened over A2A, and for which agent: only such a one is continued.</summary>
    private const string ConversationMarker = "a2a.agentId";

    private const int MaxTitleCharacters = 80;

    public bool IsDraining => drain is { IsDraining: true };

    /// <summary>The listed, enabled agents of the caller's tenant that the caller may run, in a stable order.</summary>
    public async Task<IReadOnlyList<AgentDefinition>> ListAgentsAsync(ProtocolCaller caller, CancellationToken cancellationToken)
        => (await agents.ListAsync(caller.TenantId, cancellationToken))
            .Where(agent => IsVisible(agent, caller))
            .OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(agent => agent.Id.Value)
            .ToArray();

    public async Task<AgentDefinition?> FindAgentAsync(ProtocolCaller caller, Guid agentId, CancellationToken cancellationToken)
    {
        var agent = await agents.GetAsync(new AgentId(agentId), caller.TenantId, cancellationToken: cancellationToken);
        return agent is not null && IsVisible(agent, caller) ? agent : null;
    }

    /// <summary>
    /// Creates the run and processes it in the background. Waits up to <paramref name="wait"/> for it to end or pause; the run goes on
    /// when the wait is over or the caller disconnects.
    /// </summary>
    public async Task<ExposedStart> StartAsync(
        ProtocolCaller caller,
        AgentDefinition agent,
        string message,
        TimeSpan wait,
        CancellationToken cancellationToken,
        ExposedConversation? conversation = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return new ExposedStart(null, "A message is required.");
        }

        if (message.Length > MaxMessageCharacters)
        {
            return new ExposedStart(null, $"The message is longer than {MaxMessageCharacters} characters.");
        }

        ChatSession? session = null;
        if (conversation?.ContextId is { } contextId)
        {
            session = await FindConversationAsync(conversation.Sessions, caller, agent, contextId, cancellationToken);
            if (session is null)
            {
                return new ExposedStart(null, "Unknown contextId.");
            }
        }

        var runId = new AgentRunId(Guid.NewGuid());
        var input = message;
        if (guardrails is not null)
        {
            var decision = await guardrails.EvaluateAsync(
                new GuardrailRequest(GuardrailStage.Input, input, caller.TenantId)
                {
                    AgentId = agent.Id.Value.ToString(),
                    UserId = caller.UserId,
                    RunId = runId.Value,
                    Channel = AgentChannels.Api,
                },
                cancellationToken);
            if (decision.Withholds)
            {
                return new ExposedStart(null, "The message was refused by a guardrail.");
            }

            input = decision.Content;
        }

        var opened = conversation is not null && session is null;
        if (opened)
        {
            var title = RunLabels.InputPreviewOf(input) ?? agent.Name;
            session = new ChatSession(Guid.CreateVersion7(), caller.TenantId, DateTimeOffset.UtcNow, caller.UserId)
            {
                Title = title.Length > MaxTitleCharacters ? title[..MaxTitleCharacters] : title,
                DefaultAgentId = agent.Id,
                Metadata = new() { [ConversationMarker] = agent.Id.Value.ToString() }
            };
        }

        var run = new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Created, input, caller.TenantId, DateTimeOffset.UtcNow)
        {
            SessionId = session?.Id.ToString(),
            AgentName = RunLabels.ClipAgentName(agent.Name),
            InputPreview = RunLabels.InputPreviewOf(input),
            UserId = caller.UserId,
            PermissionCeiling = PermissionCeilings.FromPrincipal(caller.User),
            ResolvedChatClientName = agent.ChatClientName,
            ResolvedModelId = agent.ModelId,
            ExecutionMode = AgentRunExecutionMode.Model,
            Channel = AgentChannels.Api,
            // Nobody at a protocol client can answer a question through this surface.
            AllowsUserQuestions = false
        };
        if (opened)
        {
            // A new conversation has an id nobody else knows yet, so there is nothing to claim.
            await conversation!.Sessions.UpsertAsync(session!, cancellationToken);
            await runs.CreateAsync(run, cancellationToken);
        }
        else if (session is not null)
        {
            // One message at a time, as in the web app: the look and the creation are one step across replicas.
            await using var claim = await SessionActivity.ClaimAsync(locks, caller.TenantId, session.Id, cancellationToken);
            if (claim is null || await IsBusyAsync(caller, session.Id.ToString(), cancellationToken))
            {
                return new ExposedStart(null, "This context is still handling an earlier message.", Busy: true);
            }

            await runs.CreateAsync(run, cancellationToken);
        }
        else
        {
            await runs.CreateAsync(run, cancellationToken);
        }

        var collector = new AnswerCollector(orchestrator, runId);
        var processing = Task.Run(
            () => BackgroundRunDispatch.RunAsync(collector, runs, eventBus, logger, runId, caller.TenantId, drain),
            CancellationToken.None);
        var finished = await Task.WhenAny(processing, Task.Delay(wait, cancellationToken)) == processing;
        cancellationToken.ThrowIfCancellationRequested();

        var current = await runs.GetAsync(runId, caller.TenantId, cancellationToken) ?? run;
        return new ExposedStart(await DescribeAsync(current, finished ? collector.Answer : null, cancellationToken), null);
    }

    /// <summary>
    /// The caller's own top-level run, or null. Another user's run, another tenant's run and a delegated child run all read as not
    /// found.
    /// </summary>
    public async Task<ExposedRun?> FindRunAsync(ProtocolCaller caller, Guid runId, CancellationToken cancellationToken)
    {
        var run = await runs.GetAsync(new AgentRunId(runId), caller.TenantId, cancellationToken);
        if (run is null
            || run.ParentRunId is not null
            || !string.Equals(run.TenantId, caller.TenantId, StringComparison.Ordinal)
            || !string.Equals(run.UserId, caller.UserId, StringComparison.Ordinal))
        {
            return null;
        }

        string? output = null;
        if (run.State == AgentRunState.Completed)
        {
            var history = await events.GetByRunAsync(run.TenantId, run.Id, 0, cancellationToken);
            output = OutputOf(history, run.Id);
        }

        return await DescribeAsync(run, output, cancellationToken);
    }

    /// <summary>The caller's newest top-level runs of one agent, about <see cref="MaxListedRuns"/> at most.</summary>
    public async Task<IReadOnlyList<AgentRun>> ListRunsAsync(ProtocolCaller caller, AgentId agentId, CancellationToken cancellationToken)
    {
        var found = new List<AgentRun>();
        RunSearchCursor? cursor = null;
        do
        {
            var page = await runs.SearchAsync(
                new RunSearchQuery(caller.TenantId)
                {
                    OwnerUserId = caller.UserId,
                    AgentId = agentId.Value,
                    IncludeChildren = false,
                    Limit = RunSearchQuery.MaxLimit,
                    Cursor = cursor
                },
                cancellationToken);
            found.AddRange(page.Items.Where(run => run.ParentRunId is null
                && string.Equals(run.UserId, caller.UserId, StringComparison.Ordinal)));
            cursor = page.Next;
        }
        while (cursor is not null && found.Count < MaxListedRuns);

        return found;
    }

    /// <summary>
    /// What happened to the caller's run after <paramref name="afterSequence"/>. The run is read before its events, so a run seen
    /// as ended has its events in the history or about to be.
    /// </summary>
    public async Task<ExposedProgress?> ReadProgressAsync(
        ProtocolCaller caller, AgentRunId runId, long afterSequence, CancellationToken cancellationToken)
    {
        var run = await runs.GetAsync(runId, caller.TenantId, cancellationToken);
        if (run is null || !string.Equals(run.UserId, caller.UserId, StringComparison.Ordinal))
        {
            return null;
        }

        var history = await events.GetByRunAsync(run.TenantId, run.Id, afterSequence, cancellationToken);
        var own = history.Where(item => item.RunId == runId && item.SourceRunId is null).OrderBy(item => item.Sequence).ToList();
        return new ExposedProgress(
            await DescribeAsync(run, null, cancellationToken),
            own.Where(item => item.Type == AgentRunEventType.OutputDeltaProduced && !string.IsNullOrEmpty(item.Message))
                .Select(item => item.Message!)
                .ToArray(),
            history.Aggregate(afterSequence, (last, item) => Math.Max(last, item.Sequence)),
            own.Exists(item => item.Type == AgentRunEventType.RunCompleted));
    }

    public async Task<ExposedCancel> CancelAsync(AgentRun run, CancellationToken cancellationToken)
    {
        if (AgentRunTransitions.IsTerminal(run.State))
        {
            return ExposedCancel.NotCancelable;
        }

        if (AgentRunTransitions.IsPaused(run.State))
        {
            try
            {
                await runtime.CancelWaitingRunAsync(run.Id, run.TenantId, cancellationToken);
                return ExposedCancel.Cancelled;
            }
            catch (InvalidOperationException)
            {
                return ExposedCancel.NotCancelable;
            }
        }

        await cancellations.RequestCancellationAsync(run.Id, cancellationToken);
        if (locks is not null
            && await UnownedRunCancellation.TryCancelAsync(run, runs, eventBus, locks, logger: logger, cancellationToken: cancellationToken))
        {
            await cancellations.ClearAsync(run.Id, cancellationToken);
            return ExposedCancel.Cancelled;
        }

        return ExposedCancel.Requested;
    }

    private static async Task<ChatSession?> FindConversationAsync(
        IChatSessionStore sessions, ProtocolCaller caller, AgentDefinition agent, string contextId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(contextId, out var sessionId))
        {
            return null;
        }

        var session = await sessions.GetAsync(sessionId, caller.TenantId, cancellationToken);
        return session is not null
            && string.Equals(session.TenantId, caller.TenantId, StringComparison.Ordinal)
            && string.Equals(session.UserId, caller.UserId, StringComparison.Ordinal)
            && session.Metadata.TryGetValue(ConversationMarker, out var owner)
            && string.Equals(owner, agent.Id.Value.ToString(), StringComparison.Ordinal)
                ? session
                : null;
    }

    /// <summary>A run executing, waiting for an approval, or asking a question that has no reply yet.</summary>
    private async Task<bool> IsBusyAsync(ProtocolCaller caller, string sessionId, CancellationToken cancellationToken)
        => await SessionActivity.FindWorkingRunAsync(runs, events, caller.TenantId, caller.UserId, sessionId, cancellationToken) is not null
            || await SessionActivity.FindRunAwaitingApprovalAsync(runs, caller.TenantId, caller.UserId, sessionId, cancellationToken) is not null
            || (runs.SupportsUserQuestions
                && (await runs.ListByStateAsync(caller.TenantId, AgentRunState.WaitingForInput, caller.UserId, 200, 0, cancellationToken))
                    .Any(run => run.ParentRunId is null && string.Equals(run.SessionId, sessionId, StringComparison.Ordinal)));

    private bool IsVisible(AgentDefinition agent, ProtocolCaller caller)
        => agent.IsEnabled
            && AgentChannels.Serves(agent, AgentChannels.Api)
            && options().Exposes(agent.Id.Value, agent.Name)
            && (string.IsNullOrWhiteSpace(agent.TenantId) || agent.TenantId.Equals(caller.TenantId, StringComparison.OrdinalIgnoreCase))
            && AgentAccessPolicy.CanRun(caller.User, agent);

    private async Task<ExposedRun> DescribeAsync(AgentRun run, string? output, CancellationToken cancellationToken)
    {
        if (run.State != AgentRunState.WaitingForApproval)
        {
            return new ExposedRun(run, run.State == AgentRunState.Completed ? output : null, null);
        }

        // A root run that waits on a delegated specialist holds the pending call on the child. Only the tool name leaves the
        // server, never its arguments.
        var targetId = await DelegatedApproval.ResolveAsync(runs, run.Id, run.TenantId, null, cancellationToken);
        var target = targetId == run.Id ? run : await runs.GetAsync(targetId, run.TenantId, cancellationToken);
        var checkpoint = target?.ToolCallCheckpoint;
        var toolName = checkpoint?.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, checkpoint.WaitingForApprovalCallId, StringComparison.Ordinal))?.ToolName;
        return new ExposedRun(run, null, toolName);
    }

    private static string? OutputOf(IReadOnlyList<AgentRunEvent> history, AgentRunId runId)
    {
        var answer = new StringBuilder();
        AgentRunEvent? completed = null;
        foreach (var runEvent in history.OrderBy(item => item.Sequence))
        {
            if (runEvent.RunId != runId || runEvent.SourceRunId is not null)
            {
                continue;
            }

            if (runEvent.Type == AgentRunEventType.OutputDeltaProduced)
            {
                answer.Append(runEvent.Message);
            }
            else if (runEvent.Type == AgentRunEventType.RunCompleted)
            {
                completed = runEvent;
            }
        }

        if (answer.Length > 0)
        {
            return answer.ToString();
        }

        return completed?.Data is { } data ? JsonRpc.Text(JsonSerializer.SerializeToElement(data), "output") : null;
    }

    /// <summary>Keeps the answer text of the run while the orchestrator streams it, so a waiting caller does not depend on when the history is stored.</summary>
    private sealed class AnswerCollector(IAgentRunOrchestrator inner, AgentRunId runId) : IAgentRunOrchestrator
    {
        private readonly StringBuilder _answer = new();

        /// <summary>Read only after the processing task ended.</summary>
        public string? Answer => _answer.Length > 0 ? _answer.ToString() : null;

        public async IAsyncEnumerable<AgentRunEvent> ProcessRunAsync(
            AgentRunId id, string tenantId, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var runEvent in inner.ProcessRunAsync(id, tenantId, cancellationToken))
            {
                if (runEvent.Type == AgentRunEventType.OutputDeltaProduced && runEvent.RunId == runId && runEvent.SourceRunId is null)
                {
                    _answer.Append(runEvent.Message);
                }

                yield return runEvent;
            }
        }
    }
}
