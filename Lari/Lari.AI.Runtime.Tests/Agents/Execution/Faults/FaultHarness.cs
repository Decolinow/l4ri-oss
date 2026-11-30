using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>
/// Builds a runtime around a scripted model, an in-memory run store and a recording event bus, runs one
/// request to its end and keeps whatever the run published, so a row of the fault matrix can state what
/// happened in a few lines.
/// </summary>
internal sealed class FaultHarness
{
    private readonly AgentRunExecutionMode _mode;
    private readonly bool _withSession;
    private readonly string _input;

    public FaultHarness(
        IEnumerable<ScriptedTurn> turns,
        RuntimeLimits? limits = null,
        AgentRunExecutionMode mode = AgentRunExecutionMode.Auto,
        FaultPlan? runStorePlan = null,
        FaultPlan? eventBusPlan = null,
        FaultPlan? messageStorePlan = null,
        bool withSession = false,
        string input = "go",
        IAgentExecutionBackend? backend = null,
        IHookService? hookService = null,
        TimeSpan? hookTimeout = null,
        RuntimeLimits? resumeLimits = null)
    {
        _mode = mode;
        _input = input;
        _withSession = withSession;
        Registry = new InMemoryAgentRegistry();
        Agent = AgentDefinitions.CreateDefault("FaultAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("SafeTool", "Safe", []),
                new ToolDescriptor("SecretTool", "Needs approval", []) { RequiresApproval = true }
            }
        };
        if (backend is not null)
        {
            Agent = Agent with { ExecutionKind = backend.ExecutionKind };
        }
        Registry.Register(Agent);

        Client = new ScriptedChatClient(turns);
        RunStore = new InMemoryRunStore();
        EventBus = new RecordingRunEventBus();
        Invoker = new CountingInvoker();
        StepStore = new InMemoryRunStepIdempotencyStore();
        ChatStore = new InMemoryChatStore();

        // The runtime sees the inner stores through a decorator only when a plan is given.
        IRunStore runStore = runStorePlan is null ? RunStore : new FaultyRunStore(RunStore, runStorePlan);
        IRunEventBus eventBus = eventBusPlan is null ? EventBus : new FaultyRunEventBus(EventBus, eventBusPlan);
        IChatMessageStore? messageStore = !withSession
            ? null
            : messageStorePlan is null ? ChatStore : new FaultyChatMessageStore(ChatStore, messageStorePlan);
        InMemoryAgentRuntime BuildRuntime(RuntimeLimits? runtimeLimits) => new(
            agentRegistry: Registry,
            chatClientProvider: new DefaultChatClientProvider(Client),
            toolInvoker: Invoker,
            runStore: runStore,
            runEventBus: eventBus,
            runtimeLimits: runtimeLimits,
            runStepIdempotencyStore: StepStore,
            executionBackends: backend is null ? null : [backend],
            sessionStore: withSession ? ChatStore : null,
            messageStore: messageStore,
            hookService: hookService,
            hookTimeout: hookTimeout);
        Runtime = BuildRuntime(limits);
        // A wall-clock limit that belongs to the resumed leg only: the first leg must reach its approval pause however
        // slowly the machine runs, so it runs under the runtime's own (generous) limits and the resume gets the short one.
        ResumeRuntime = resumeLimits is null ? Runtime : BuildRuntime(resumeLimits);
    }

    public InMemoryAgentRegistry Registry { get; }

    public AgentDefinition Agent { get; }

    public ScriptedChatClient Client { get; }

    public InMemoryRunStore RunStore { get; }

    public RecordingRunEventBus EventBus { get; }

    public CountingInvoker Invoker { get; }

    public InMemoryRunStepIdempotencyStore StepStore { get; }

    public InMemoryChatStore ChatStore { get; }

    public InMemoryAgentRuntime Runtime { get; }

    /// <summary>The runtime that resumes a paused run; <see cref="Runtime"/> unless the harness was given <c>resumeLimits</c>.</summary>
    public InMemoryAgentRuntime ResumeRuntime { get; }

    /// <summary>The id the run is started under, so the run can be read even when no event was returned.</summary>
    public AgentRunId RunId { get; } = AgentRunId.Create();

    public Guid SessionId { get; } = Guid.NewGuid();

    /// <summary>The exception that left the run enumeration, if any.</summary>
    public Exception? Failure { get; private set; }

    public AgentRunRequest Request()
        => new(Agent.Id, _input)
        {
            TenantId = string.Empty,
            RunId = RunId.Value,
            SessionId = _withSession ? SessionId.ToString() : null,
            ExecutionMode = _mode
        };

    /// <summary>
    /// Enumerates the run to its end. An exception that leaves the enumeration is kept in
    /// <see cref="Failure"/>; the events returned before it are still returned.
    /// </summary>
    public async Task<List<AgentRunEvent>> RunToEndAsync(
        CancellationToken cancellationToken,
        Action<AgentRunEvent>? onEvent = null)
    {
        var events = new List<AgentRunEvent>();
        try
        {
            await foreach (var runEvent in Runtime.RunAsync(Request(), cancellationToken))
            {
                events.Add(runEvent);
                onEvent?.Invoke(runEvent);
            }
        }
        catch (Exception exception)
        {
            Failure = exception;
        }

        return events;
    }

    /// <summary>
    /// Approves the call the run is paused on and enumerates <c>ResumeAsync</c> to its end, keeping an exception that
    /// leaves the enumeration in <see cref="Failure"/> like <see cref="RunToEndAsync"/> does.
    /// </summary>
    public async Task<List<AgentRunEvent>> ResumeToEndAsync(
        string approvedCallId,
        CancellationToken cancellationToken,
        Action<AgentRunEvent>? onEvent = null)
    {
        var events = new List<AgentRunEvent>();
        try
        {
            await ResumeRuntime.ApproveToolAsync(RunId, string.Empty, approvedCallId, decidedBy: "approver-1", cancellationToken: CancellationToken.None);
            await foreach (var runEvent in ResumeRuntime.ResumeAsync(RunId, string.Empty, cancellationToken))
            {
                events.Add(runEvent);
                onEvent?.Invoke(runEvent);
            }
        }
        catch (Exception exception)
        {
            Failure = exception;
        }

        return events;
    }

    /// <summary>
    /// Stores the run of <see cref="RunId"/> and moves it to <paramref name="state"/> along the legal transitions, as
    /// if a worker had stopped there.
    /// </summary>
    public async Task<AgentRun> SeedRunAsync(AgentRunState state)
    {
        var run = new AgentRun(RunId, Agent.Id, Agent.VersionId, AgentRunState.Created, "go", string.Empty, DateTimeOffset.UtcNow);
        await RunStore.CreateAsync(run, CancellationToken.None);
        AgentRunState[] path = state switch
        {
            AgentRunState.Created => [],
            AgentRunState.Queued => [AgentRunState.Queued],
            AgentRunState.Running => [AgentRunState.Queued, AgentRunState.Running],
            AgentRunState.WaitingForApproval => [AgentRunState.Queued, AgentRunState.Running, AgentRunState.WaitingForApproval],
            _ => [AgentRunState.Queued, AgentRunState.Running, state]
        };
        foreach (var step in path)
        {
            await RunStore.UpdateStateAsync(RunId, step, CancellationToken.None);
        }

        return (await GetRunAsync())!;
    }

    /// <summary>The stored run, read without a token.</summary>
    public async Task<AgentRun?> GetRunAsync()
        => await RunStore.GetAsync(RunId, string.Empty, CancellationToken.None);
}

/// <summary>Counts the tool calls that reach the invoker, by tool-use id.</summary>
internal sealed class CountingInvoker : IToolInvoker
{
    public List<string> Invoked { get; } = [];

    /// <summary>Runs inside every invocation, for example to cancel the run's token from within a tool.</summary>
    public Action? OnInvoke { get; set; }

    /// <summary>Awaited inside every invocation after it is counted; a tool that never returns waits on the token.</summary>
    public Func<CancellationToken, Task>? Behaviour { get; set; }

    public async ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
    {
        Invoked.Add(context.ToolUseId);
        OnInvoke?.Invoke();
        if (Behaviour is not null)
        {
            await Behaviour(cancellationToken);
        }

        return new ToolInvocationResult(context.ToolUseId, "ok");
    }
}

/// <summary>An in-memory run event bus that also keeps every published event for assertions.</summary>
internal sealed class RecordingRunEventBus : IRunEventBus
{
    private readonly InMemoryRunEventBus _inner = new();

    public List<AgentRunEvent> Published { get; } = [];

    public async ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        await _inner.PublishAsync(runEvent, cancellationToken);
        Published.Add(runEvent);
    }

    public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId,
        long? afterSequence = null,
        CancellationToken cancellationToken = default)
        => _inner.SubscribeAsync(runId, afterSequence, cancellationToken);

    public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        => _inner.GetLastSequenceAsync(runId, cancellationToken);
}
