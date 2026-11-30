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

/// <summary>
/// The agent runtime that runs on the chat clients registered in the host, keeping its state in memory.
/// </summary>
public sealed class InMemoryAgentRuntime : IAgentRuntime
{
    private readonly IAgentRegistry _agentRegistry;
    // Null when the host registered none: the DefaultAgent then keeps whatever provider its definition names.
    private readonly IDefaultAgentProviderResolver? _defaultAgentProviderResolver;
    private readonly IChatClientProvider _chatClientProvider;
    private readonly IToolInvoker _toolInvoker;
    private readonly IToolCallPipeline _toolPipeline;
    private readonly Lari.AI.Runtime.BackgroundActions.IBackgroundActionService? _backgroundActions;
    private readonly IToolRegistry? _toolRegistry;
    private readonly IToolExposurePolicy _toolExposurePolicy;
    private readonly IToolOutputMaterializer _toolOutputMaterializer;
    private readonly IRunStore _runStore;
    private readonly IRunEventBus _runEventBus;
    private readonly RunOwnershipRegistry _runOwnerships;
    private readonly IChatSessionStore? _sessionStore;
    private readonly IChatMessageStore? _messageStore;
    private readonly ILariAuthorizationService _authorizationService;
    private readonly IPricingService? _pricingService;
    private readonly ICostCalculator _costCalculator;
    private readonly IBudgetService? _budgetService;
    private readonly IHookService? _hookService;
    private readonly IPlaceholderTextSubstitutionService _placeholderSubstitution;
    private readonly IRunStepIdempotencyStore _runStepIdempotencyStore;
    private readonly IMemoryContextInjector? _memoryContextInjector;
    private readonly RuntimeLimits _runtimeLimits;
    private readonly RuntimeContextOptions _contextOptions;
    // Explicit constructor override, if any; otherwise the runtime picks
    // between _extractiveContextCompactor and _summarizingContextCompactor
    // per call based on RuntimeContextBudget.Strategy. See
    // ResolveContextCompactor.
    private readonly IContextCompactor? _contextCompactorOverride;
    private readonly IContextCompactor _extractiveContextCompactor;
    private readonly IContextCompactor _summarizingContextCompactor;
    private readonly IContextLengthExceededDetector _contextLengthExceededDetector;
    private readonly IUsageLedgerWriter? _ledgerWriter;
    private readonly ILogger<InMemoryAgentRuntime>? _logger;

    // The durable event history (a second source for the sequence seed, see SeqForAsync) and the shared allocator, both null when the
    // host registered none: the runtime then seeds from the bus alone and counts in process.
    private readonly IAgentRunEventStore? _runEventStore;
    private readonly IRunEventSequenceAllocator? _sequenceAllocator;
    private readonly Lari.AI.Runtime.Conversations.LargeInput.ILargeInputStore? _largeInputStore;
    private readonly BillingOptions _billingOptions;
    private readonly Lari.AI.Runtime.Observability.Application.ModelCallTelemetry _modelTelemetry;

    // (provider, model) pairs already warned about as unpriced, so a model is reported once per process.
    private static readonly ConcurrentDictionary<string, byte> UnpricedModelsWarned = new(StringComparer.OrdinalIgnoreCase);
    private readonly IAgentTopologyResolver? _agentTopologyResolver;
    private readonly ISkillCatalog _skillCatalog;
    private readonly ISkillActivationStore _skillActivationStore;
    private readonly IReadOnlyDictionary<string, IAgentExecutionBackend> _executionBackends;
    private readonly IRunContinuationDispatcher? _continuationDispatcher;
    private readonly ICliApprovalStore? _cliApprovals;
    private readonly IRunArtifactStore? _artifactStore;
    private readonly int _maxCliApprovalPauses;
    private readonly TimeSpan _hookTimeout;
    // Null when the host registered none: the delegated task is then passed to the child unchanged.
    private readonly IDelegationInputFormatter? _delegationInputFormatter;

    // How long one hook call may take before the run goes on without it.
    private static readonly TimeSpan DefaultHookTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The stored run is in a state that cannot be started, for example because another worker is running it.</summary>
    private sealed class RunNotStartableException(string message) : InvalidOperationException(message);

    // A run paused for approval that has no durable message history (no session) keeps its model transcript in its
    // checkpoint (ToolCallCheckpoint.TranscriptJson), so any instance can resume it. The link between a delegated
    // child and its parent is stored on the child's run record.

    /// <summary>Creates the runtime; the registries and stores that are not given are in-memory ones.</summary>
    public InMemoryAgentRuntime(
        IAgentRegistry? agentRegistry = null,
        IChatClientProvider? chatClientProvider = null,
        IToolInvoker? toolInvoker = null,
        IRunStore? runStore = null,
        IRunEventBus? runEventBus = null,
        RuntimeLimits? runtimeLimits = null,
        IToolRegistry? toolRegistry = null,
        IChatSessionStore? sessionStore = null,
        IChatMessageStore? messageStore = null,
        ILariAuthorizationService? authorizationService = null,
        IPricingService? pricingService = null,
        ICostCalculator? costCalculator = null,
        IBudgetService? budgetService = null,
        IHookService? hookService = null,
        IPlaceholderTextSubstitutionService? placeholderSubstitutionService = null,
        IPlaceholderRegistry? placeholderRegistry = null,
        IRunStepIdempotencyStore? runStepIdempotencyStore = null,
        IMemoryContextInjector? memoryContextInjector = null,
        IUsageLedgerWriter? ledgerWriter = null,
        ILogger<InMemoryAgentRuntime>? logger = null,
        RuntimeContextOptions? contextOptions = null,
        IToolExposurePolicy? toolExposurePolicy = null,
        IToolOutputMaterializer? toolOutputMaterializer = null,
        IAgentTopologyResolver? agentTopologyResolver = null,
        IContextCompactor? contextCompactor = null,
        IContextLengthExceededDetector? contextLengthExceededDetector = null,
        ISkillCatalog? skillCatalog = null,
        ISkillActivationStore? skillActivationStore = null,
        IEnumerable<IAgentExecutionBackend>? executionBackends = null,
        IModelCallUsageRecorder? modelCallUsageRecorder = null,
        IRunContinuationDispatcher? continuationDispatcher = null,
        TimeSpan? hookTimeout = null,
        IToolCallPipeline? toolCallPipeline = null,
        BillingOptions? billingOptions = null,
        ICliApprovalStore? cliApprovalStore = null,
        int maxCliApprovalPauses = 5,
        IRunArtifactStore? artifactStore = null,
        RunOwnershipRegistry? runOwnerships = null,
        IDelegationInputFormatter? delegationInputFormatter = null,
        Lari.AI.Runtime.BackgroundActions.IBackgroundActionService? backgroundActions = null,
        Lari.AI.Runtime.Conversations.LargeInput.ILargeInputStore? largeInputStore = null,
        Lari.AI.Runtime.Observability.Application.ModelCallTelemetry? modelTelemetry = null,
        IDefaultAgentProviderResolver? defaultAgentProviderResolver = null,
        IAgentRunEventStore? runEventStore = null,
        IRunEventSequenceAllocator? sequenceAllocator = null)
    {
        _runEventStore = runEventStore;
        _sequenceAllocator = sequenceAllocator;
        _defaultAgentProviderResolver = defaultAgentProviderResolver;
        _backgroundActions = backgroundActions;
        _modelTelemetry = modelTelemetry ?? new Lari.AI.Runtime.Observability.Application.ModelCallTelemetry();
        _largeInputStore = largeInputStore;
        _delegationInputFormatter = delegationInputFormatter;
        _runOwnerships = runOwnerships ?? RunOwnershipRegistry.Default;
        _artifactStore = artifactStore;
        _cliApprovals = cliApprovalStore;
        _maxCliApprovalPauses = Math.Max(1, maxCliApprovalPauses);
        _billingOptions = billingOptions ?? new BillingOptions();
        _agentRegistry = agentRegistry ?? new InMemoryAgentRegistry();
        _chatClientProvider = chatClientProvider ?? new DefaultChatClientProvider();
        _toolRegistry = toolRegistry ?? new InMemoryToolRegistry(_agentRegistry);
        _toolInvoker = toolInvoker ?? new DefaultToolInvoker(_toolRegistry as InMemoryToolRegistry);
        _runStore = runStore ?? new InMemoryRunStore();
        _runEventBus = runEventBus ?? new InMemoryRunEventBus();
        _runtimeLimits = runtimeLimits ?? RuntimeLimits.Default;
        _contextOptions = contextOptions ?? new RuntimeContextOptions();
        _contextCompactorOverride = contextCompactor;
        _extractiveContextCompactor = new ExtractiveContextCompactor();
        _summarizingContextCompactor = new SummarizingContextCompactor(_chatClientProvider, usageRecorder: modelCallUsageRecorder);
        _contextLengthExceededDetector = contextLengthExceededDetector ?? new HeuristicContextLengthExceededDetector();
        _sessionStore = sessionStore;
        _messageStore = messageStore;
        _authorizationService = authorizationService ?? new DefaultAuthorizationService();
        _toolExposurePolicy = toolExposurePolicy
            ?? new DefaultToolExposurePolicy(
                _authorizationService,
                new DefaultAgentAccessPolicy());
        _toolOutputMaterializer = toolOutputMaterializer
            ?? new DefaultToolOutputMaterializer();
        _pricingService = pricingService;
        _costCalculator = costCalculator ?? new DefaultCostCalculator();
        _budgetService = budgetService;
        _hookService = hookService;
        _runStepIdempotencyStore = runStepIdempotencyStore ?? new InMemoryRunStepIdempotencyStore();
        _toolPipeline = toolCallPipeline
            ?? new DefaultToolCallPipeline(
                _toolInvoker,
                _toolRegistry,
                _authorizationService,
                _runStepIdempotencyStore,
                _toolOutputMaterializer,
                _runtimeLimits);
        _placeholderSubstitution = placeholderSubstitutionService
            ?? DefaultPlaceholderTextSubstitutionService.CreateDefault(placeholderRegistry, _toolPipeline);
        _memoryContextInjector = memoryContextInjector;
        _ledgerWriter = ledgerWriter;
        _logger = logger;
        // Delegation must remain available for library hosts that construct
        // the runtime directly and do not register AddLariAgentOrchestration.
        // The API can still inject its richer resolver with access/knowledge
        // base services through the constructor override.
        _agentTopologyResolver = agentTopologyResolver
            ?? new DefaultAgentTopologyResolver(_agentRegistry);
        _skillCatalog = skillCatalog ?? new InMemorySkillCatalog();
        _skillActivationStore = skillActivationStore ?? new InMemorySkillActivationStore();
        _continuationDispatcher = continuationDispatcher;
        _hookTimeout = hookTimeout ?? DefaultHookTimeout;
        _executionBackends = (executionBackends ?? []).ToDictionary(
            backend => backend.ExecutionKind, StringComparer.OrdinalIgnoreCase);
    }

    private static string CompactionStrategyLabel(CompactionStrategy strategy)
        => strategy == CompactionStrategy.Summarized ? "summarized" : "extractive";

    /// <summary>
    /// An explicit constructor override always wins (used by tests to spy on
    /// compaction). Otherwise the compactor is picked per call from the
    /// resolved <see cref="RuntimeContextBudget.Strategy"/>, so a model
    /// profile can opt in to <see cref="CompactionStrategy.Summarized"/>
    /// without a global configuration change.
    /// </summary>
    private IContextCompactor ResolveContextCompactor(RuntimeContextBudget budget)
        => _contextCompactorOverride
            ?? (budget.Strategy == CompactionStrategy.Summarized
                ? _summarizingContextCompactor
                : _extractiveContextCompactor);

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> RunAsync(
        AgentRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var runId = request.RunId.HasValue ? new AgentRunId(request.RunId.Value) : AgentRunId.Create();
        request = request with { RunId = runId.Value };

        // Enforce the run-level wall-clock budget: without it, a hung tool call or a model stream that never
        // completes could run indefinitely. The limit has its own source, so a timeout is told apart from a
        // cancellation by the caller.
        using var timeoutCts = _runtimeLimits.MaxExecutionDuration > TimeSpan.Zero
            ? new CancellationTokenSource(_runtimeLimits.MaxExecutionDuration)
            : null;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts?.Token ?? CancellationToken.None);

        // Every log line of the run (and of its supervisor) carries run_id, session_id and the keyed user_hash.
        var logScope = RunLogScope.CreateState(
            runId.Value,
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId),
            request.TenantId,
            request.UserId,
            request.AgentId.Value);
        await foreach (var evt in RunLogScope.Wrap(_logger, logScope, SuperviseAsync(
            RunCoreAsync(request, runCts.Token),
            runId,
            request.TenantId,
            cancellationToken,
            runCts.Token)))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Runs <paramref name="inner"/> and makes sure the run ends in exactly one terminal state, whatever leaves it: a
    /// cancellation ends the run <c>Cancelled</c>, anything else ends it <c>Failed</c>, and the matching terminal event
    /// is returned instead of the exception. An exception is still thrown when no run exists yet, when the run is waiting
    /// for approval (it is resumable and keeps its state), and for a breach of the budget that the loop reported itself.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> SuperviseAsync(
        IAsyncEnumerable<AgentRunEvent> inner,
        AgentRunId runId,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken callerToken,
        CancellationToken runToken)
    {
        await using var enumerator = inner.GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            bool hasNext;
            Exception? failure = null;
            try
            {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (Exception ex)
            {
                failure = ex;
                hasNext = false;
            }

            if (failure is null)
            {
                if (!hasNext)
                {
                    yield break;
                }

                yield return enumerator.Current;
                continue;
            }

            var (rethrow, terminalEvent) = await EndRunAfterFailureAsync(failure, runId, tenantId, callerToken, runToken);
            if (rethrow)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            if (terminalEvent is not null)
            {
                yield return terminalEvent;
            }

            yield break;
        }
    }

    /// <summary>Marks a budget exception whose <c>BudgetExceeded</c> event the loop already published.</summary>
    private const int MaxRunStartedInputCharacters = 4000;

    private static string ClipRunInput(string input)
        => input.Length <= MaxRunStartedInputCharacters ? input : input[..MaxRunStartedInputCharacters];

    /// <summary>
    /// The data of a <c>RunCompleted</c> event: the final response of the run, clipped to the same 4,000 characters as the
    /// <c>RunStarted</c> input (the chat keeps the whole text), with its full length and a clipped flag. A run that ended
    /// without a response has no data. The clip is applied here, before the event is persisted or published; the text is never
    /// copied into a span attribute or a log entry.
    /// </summary>
    private static object? RunCompletedData(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }

        var clip = output.Length <= MaxRunStartedInputCharacters
            ? output
            : output[..(char.IsHighSurrogate(output[MaxRunStartedInputCharacters - 1])
                ? MaxRunStartedInputCharacters - 1
                : MaxRunStartedInputCharacters)];
        return new
        {
            output = clip,
            outputCharacters = output.Length,
            outputTruncated = output.Length > MaxRunStartedInputCharacters
        };
    }

    private const string BudgetEventPublishedKey = "lari.budgetEventPublished";

    /// <summary>Marks an exception that came out of the model stream: its run is ended with a <c>RunFailed</c> event.</summary>
    private const string ModelStreamFailureKey = "lari.modelStreamFailure";

    private async ValueTask<(bool Rethrow, AgentRunEvent? TerminalEvent)> EndRunAfterFailureAsync(
        Exception failure,
        AgentRunId runId,
        string tenantId,
        CancellationToken callerToken,
        CancellationToken runToken)
    {
        try
        {
            // A run this call refused to start belongs to whoever runs it (another worker, or nobody): it is not ended here.
            if (failure is RunNotStartableException)
            {
                return (true, null);
            }

            // A node that lost its lease writes nothing about the run: the failure reaches the orchestrator as it is.
            if (OwnershipOf(runId)?.IsLost == true)
            {
                return (true, null);
            }

            var run = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
            if (run is null || run.State == AgentRunState.WaitingForApproval)
            {
                return (true, null);
            }

            if (failure is LariException { Category: LariErrorCategory.BudgetExceeded } budgetFailure
                && (budgetFailure.Data.Contains(BudgetEventPublishedKey) || !budgetFailure.Data.Contains(ModelStreamFailureKey)))
            {
                // The loop (or the cost budget of a tool) already reported the budget stop. A provider that refuses a model call for
                // its own credits (HTTP 402) is mapped to the same category but published nothing: it ends below as RunFailed.
                LogRunFailureOnce(failure, "Run stopped by a budget. RunId={RunId} Tenant={TenantId}", runId.Value, tenantId);
                await FinishAsync(
                    runId, tenantId, AgentRunState.Failed, AgentRunEventType.BudgetExceeded, failure.Message, failure.Message, publish: false);
                return (true, null);
            }

            if (runToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
            {
                return (false, await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.TimedOut,
                    AgentRunEventType.RunFailed,
                    "Run exceeded its maximum execution duration.",
                    "MaxExecutionDuration reached",
                    data: new { reason = "timed_out" }));
            }

            if (callerToken.IsCancellationRequested)
            {
                return (false, await FinishAsync(
                    runId, tenantId, AgentRunState.Cancelled, AgentRunEventType.RunCancelled, "Run cancelled.", "Cancellation requested"));
            }

            if (failure is Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException notConfigured)
            {
                // Logged once as a Warning where the provider was resolved; a failure from anywhere else is logged here (still once, no stack trace).
                if (!notConfigured.Data.Contains("lari.logged"))
                {
                    _logger?.LogWarning(
                        "Run failed: provider not configured. RunId={RunId} TenantHash={TenantHash} Provider={Provider} ErrorCode={ErrorCode} MissingParameters={MissingParameters}",
                        runId.Value,
                        _modelTelemetry.TenantHash(tenantId),
                        notConfigured.ModuleName,
                        Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException.ErrorCode,
                        string.Join(",", notConfigured.MissingParameters));
                }

                // The event carries a stable code for clients.
                return (false, await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    notConfigured.Message,
                    notConfigured.Message,
                    data: new
                    {
                        reason = Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException.ErrorCode,
                        errorCode = Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException.ErrorCode,
                        provider = notConfigured.ModuleName,
                        missingParameters = notConfigured.MissingParameters,
                    }));
            }

            LogRunFailureOnce(failure, "Run failed. RunId={RunId} Tenant={TenantId}", runId.Value, tenantId);
            return (false, await FinishAsync(
                runId, tenantId, AgentRunState.Failed, AgentRunEventType.RunFailed, failure.Message, failure.Message,
                failureReason: RunFailureReasons.FromException(failure)));
        }
        catch (Exception ending)
        {
            // The run could not be ended here either. The original failure is the one to report.
            ErrorLog(ending, "Run could not be ended after a failure. RunId={RunId} Tenant={TenantId}", runId.Value, tenantId);
            return (true, null);
        }
    }

    /// <summary>A CLI run that continues after an approval: the pauses it has used so far, and no new run record to create.</summary>
    private sealed record CliResumeState(int PauseCount);

    private async IAsyncEnumerable<AgentRunEvent> RunCoreAsync(
        AgentRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        CliResumeState? cliResume = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var agent = await _agentRegistry.GetAsync(request.AgentId, request.TenantId, null, cancellationToken);
        if (agent is null)
        {
            throw new InvalidOperationException($"Agent '{request.AgentId.Value}' not found in registry.");
        }
        if (!agent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is disabled.");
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
        var context = new AgentExecutionContext(agent, request, runId, _runtimeLimits);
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

        var existingRun = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (cliResume is null && existingRun != null && existingRun.State is not (AgentRunState.Created or AgentRunState.Queued))
        {
            throw new RunNotStartableException($"Cannot run agent: current state {existingRun.State} cannot be started.");
        }

        var run = new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Created, request.Input, tenantId, DateTimeOffset.UtcNow)
        {
            // The name and the preview are written once, here (a run the API created as a shell already carries them): the run history
            // shows them after the agent is deleted and searches the preview. A delegated child carries its own agent's name.
            AgentName = RunLabels.ClipAgentName(agent.Name),
            InputPreview = RunLabels.InputPreviewOf(LargeInputNotice.PlainText(request.Input)),
            SessionId = request.SessionId,
            UserId = request.UserId,
            ExecutionMode = request.ExecutionMode,
            ResolvedChatClientName = agent.ChatClientName,
            ResolvedModelId = agent.ModelId,
            ParentRunId = request.ParentRunId,
            RootRunId = request.RootRunId,
            DelegationDepth = request.DelegationDepth,
            DelegationChain = request.DelegationChain,
            ParentChatClientName = request.ParentChatClientName,
            ParentModelId = request.ParentModelId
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

        if (_runtimeLimits.MaxIterations <= 0)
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
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // The supervisor knows why the run stopped (the caller cancelled, or the time limit fired) and ends it.
        cancellationToken.ThrowIfCancellationRequested();

        await _runStore.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None);

        if (!string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
        {
            var backend = _executionBackends[agent.ExecutionKind];
            var output = new System.Text.StringBuilder();
            var sessionId = backendSessionId;
            if (sessionId.HasValue)
            {
                var history = await _messageStore!.GetHistoryAsync(sessionId.Value, tenantId, 50, cancellationToken);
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
                            previousCompleted = previousRun?.State == AgentRunState.Completed;
                            completedRuns[previousRunId] = previousCompleted;
                        }
                        if (!previousCompleted) continue;
                    }
                    // A recalled-memory block is for the model loop; an external CLI keeps its own context.
                    if (ChatMessageKinds.IsRecalledMemory(message)) continue;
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

                context = context with { History = authorizedHistory };
            }
            if (sessionId.HasValue && _messageStore is not null)
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    // Stored in the canonical form; this run's CLI got the delivery its profile allows (request.Input).
                    Content = LargeInputNotice.Canonicalize(request.Input),
                    Metadata = LargeInputMetadata(request.Input),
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
                        var projected = cachedForAdmission.TotalUsage.TotalProcessedTokens + cachedForAdmission.EmbeddingTokens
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
                sessionId?.ToString() ?? string.Empty, Math.Max(1, _runtimeLimits.MaxToolCalls), attemptUsage, seq);
            context = context with { ToolGateway = toolGateway };
            toolGateway.DelegationContext = context;
            toolGateway.RunActivity = activity;

            // Metrics only carry the execution kind and a fixed outcome; ids, prompts and output never become labels.
            var cliStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var cliOutcome = "failed";
            var cliFirstTextSeen = false;
            try
            {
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
                await foreach (var bridged in DrainBridgedCallsAsync(toolGateway, runId, seq, tenantId, context, CancellationToken.None))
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

            await foreach (var bridged in DrainBridgedCallsAsync(toolGateway, runId, seq, tenantId, context, CancellationToken.None))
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
                        AgentId: agent.Id.Value.ToString(), AgentName: agent.Name,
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
                    Data = new LariUsageRecorded(measured, cliCost, cliCurrency)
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
                            AgentId: agent.Id.Value.ToString(), AgentName: agent.Name,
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
                            RootRunId: request.RootRunId?.Value.ToString()),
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
                                cachedSession.TotalUsage.TotalProcessedTokens + cachedSession.EmbeddingTokens + measured.TotalProcessedTokens,
                                CancellationToken.None);
                        }
                        catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                        {
                            conversationBreach = ex;
                        }
                    }
                    if (conversationBreach is null)
                        _ = UpdateSessionUsageCacheAsync(sessionId.Value, tenantId, route?.Provider ?? agent.ExecutionKind, kindModel, measured, cliCost ?? 0m, cliCurrency);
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
                    await _runStore.SetToolCallCheckpointAsync(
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
                await _runStore.SetToolCallCheckpointAsync(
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
                        requiresApproval = true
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
                    data: timedOut ? new { reason = "timed_out" } : null);
                if (failed is not null)
                {
                    yield return failed;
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
                data: RunCompletedData(output.ToString()));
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
                agent.ChatClientName, tenantId, agent.ProviderOptions, cancellationToken);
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

    private async Task<IReadOnlyList<AIFunction>> GetAIFunctionsAsync(
        AgentDefinition agent,
        AgentRunId runId,
        string tenantId,
        string userId,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        var functions = new List<AIFunction>();
        var offersBackgroundTool = false;

        if (_toolRegistry != null)
        {
            // Only explicit agent tools are visible on the first model turn.
            // Runtime/file/memory/knowledge capabilities are progressive skills;
            // their descriptors are added only after the agent reads the matching
            // skill for this run. The descriptor is still resolved and authorized
            // through the same policy as any other tool.
            var toolNames = agent.Tools
                .Select(t => t.Name)
                .ToList();
            if (agent.Kind != AgentKind.BuiltInDefaultOrchestrator
                && agent.KnowledgeBases.Count > 0)
            {
                toolNames.Add("search_knowledge_base");
                toolNames.Add("search_document");
            }

            // Skills: search_skills/read_skill are only offered to an agent with at least one catalog association. A skill's own
            // AllowedTools join the list at its very end (see below) once the agent has read the skill in this run or an earlier
            // turn of the conversation.
            if (agent.SkillBindings.Count > 0)
            {
                toolNames.Add(SkillTools.SearchSkillsToolName);
                toolNames.Add(SkillTools.ReadSkillToolName);
            }

            foreach (var name in toolNames.Distinct())
            {
                // The registry is the authoritative source for discovered/reflection tools,
                // but an AgentDefinition may intentionally carry a static descriptor for a
                // custom IToolInvoker (and this is also how lightweight hosts provide tools in
                // tests). Preserve that explicit declaration without making every registry tool
                // visible to every agent.
                var descriptor = await ResolveToolDescriptorAsync(agent, name, tenantId, cancellationToken);
                if (descriptor != null
                    && await ShouldExposeToolAsync(descriptor, tenantId, userId, cancellationToken))
                {
                    functions.Add(new DescriptorAIFunction(descriptor));
                    offersBackgroundTool |= descriptor.ExecutionMode == ToolExecutionMode.Background;
                }
            }

            // An agent that can start a background action must also be able to ask what became of it: the result is never added to the
            // run, so these two read-only tools are the only way back. They are offered with the first background tool.
            if (offersBackgroundTool && _backgroundActions is not null)
            {
                foreach (var queryToolName in new[] { BackgroundActionTools.GetToolName, BackgroundActionTools.ListToolName })
                {
                    if (functions.Any(function => string.Equals(function.Name, queryToolName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var queryDescriptor = await ResolveToolDescriptorAsync(agent, queryToolName, tenantId, cancellationToken);
                    if (queryDescriptor != null
                        && await ShouldExposeToolAsync(queryDescriptor, tenantId, userId, cancellationToken))
                    {
                        functions.Add(new DescriptorAIFunction(queryDescriptor));
                    }
                }
            }
        }

        // 2. Expose delegation targets as synthetic functions,
        // one per allowed target, so the model can request a handoff the
        // same way it requests any other tool.
        foreach (var (target, functionName) in NameDelegationFunctions(
            await ResolveDelegationTargetsAsync(agent, tenantId, userId, cancellationToken)))
        {
            functions.Add(new DelegateAIFunction(target.Id, target.Name, target.Description, functionName));
        }

        // The tools of the active skills come last, in the order the skills were first activated. That is where AppendOnlyTools puts the
        // tools of a skill read in the middle of a run, so the list a later turn starts with is the list the earlier turn ended with and
        // the provider's cached prefix (tools, system, messages) stays valid. Every tool still goes through the descriptor resolution and
        // the exposure checks of any other tool: a skill can narrow, never widen, what the caller may use.
        if (_toolRegistry != null && agent.SkillBindings.Count > 0)
        {
            var active = await ResolveActiveSkillsAsync(agent, runId, sessionId, userId, tenantId, cancellationToken);
            var skillOffersBackgroundTool = false;
            foreach (var (name, descriptor) in await ResolveSkillToolsAsync(agent, active, tenantId, userId, cancellationToken))
            {
                if (descriptor is not null && !functions.Any(function => string.Equals(function.Name, name, StringComparison.Ordinal)))
                {
                    functions.Add(new DescriptorAIFunction(descriptor));
                    skillOffersBackgroundTool |= descriptor.ExecutionMode == ToolExecutionMode.Background;
                }
            }

            // A skill that grants a background tool brings the two query tools with it, right after it, as the first background tool of
            // an agent always does.
            if (skillOffersBackgroundTool && _backgroundActions is not null)
            {
                foreach (var queryToolName in new[] { BackgroundActionTools.GetToolName, BackgroundActionTools.ListToolName })
                {
                    if (functions.Any(function => string.Equals(function.Name, queryToolName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var queryDescriptor = await ResolveToolDescriptorAsync(agent, queryToolName, tenantId, cancellationToken);
                    if (queryDescriptor != null
                        && await ShouldExposeToolAsync(queryDescriptor, tenantId, userId, cancellationToken))
                    {
                        functions.Add(new DescriptorAIFunction(queryDescriptor));
                    }
                }
            }
        }

        return functions;
    }

    /// <summary>A catalog skill that is active for the run: its binding (which narrows the grant) and the current definition.</summary>
    private sealed record ActiveSkill(AgentSkillBinding Binding, SkillDefinition Skill)
    {
        /// <summary>The skill's <c>AllowedTools</c>, narrowed by the binding's override when it is not empty; never wider.</summary>
        public IReadOnlyList<string> GrantedTools => Binding.ToolOverride is { Count: > 0 } toolOverride
            ? Skill.AllowedTools.Intersect(toolOverride, StringComparer.OrdinalIgnoreCase).ToArray()
            : Skill.AllowedTools.ToArray();
    }

    private static bool SessionBelongsTo(ChatSession session, string userId)
        => string.IsNullOrEmpty(session.UserId) || string.Equals(session.UserId, userId, StringComparison.Ordinal);

    /// <summary>
    /// Whether the skill can be active for the agent now, and why not when it cannot. <paramref name="stored"/> is the conversation's
    /// record of the activation: a different version or owner (a tenant override of a shared skill) than the one that was read drops it.
    /// </summary>
    private async ValueTask<(ActiveSkill? Active, string? DropReason)> EvaluateSkillAsync(
        AgentDefinition agent,
        string skillKey,
        SessionSkillActivation? stored,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var binding = agent.SkillBindings.FirstOrDefault(candidate =>
            candidate.IsEnabled && string.Equals(candidate.SkillKey, skillKey, StringComparison.OrdinalIgnoreCase));
        if (binding is null)
        {
            return (null, "binding-removed");
        }

        var skill = await _skillCatalog.GetAsync(skillKey, tenantId, cancellationToken);
        if (skill is null)
        {
            return (null, "skill-missing");
        }

        if (!skill.IsEnabled)
        {
            return (null, "skill-disabled");
        }

        if (stored is not null)
        {
            if (skill.Version != stored.Version)
            {
                return (null, "version-changed");
            }

            if (!string.Equals(skill.TenantId ?? string.Empty, stored.SkillTenantId ?? string.Empty, StringComparison.Ordinal))
            {
                return (null, "owner-changed");
            }
        }

        return (new ActiveSkill(binding, skill), null);
    }

    /// <summary>
    /// The skills active for the agent in this run, validated now, in a deterministic order: first the conversation's activations (the
    /// session record, in the order of first activation, only for the same agent and the session's own user), then skills read in this
    /// run that the session does not hold (a run without a session, a limit of 0), by key.
    /// </summary>
    private async ValueTask<IReadOnlyList<ActiveSkill>> ResolveActiveSkillsAsync(
        AgentDefinition agent,
        AgentRunId runId,
        string? sessionId,
        string userId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var active = new List<ActiveSkill>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_sessionStore is not null && Guid.TryParse(sessionId, out var parsedSessionId)
            && await _sessionStore.GetAsync(parsedSessionId, tenantId, cancellationToken) is { } session
            && SessionBelongsTo(session, userId))
        {
            foreach (var entry in session.ActiveSkills.Where(entry => entry.AgentId.Value == agent.Id.Value))
            {
                var (skill, _) = await EvaluateSkillAsync(agent, entry.SkillKey, entry, tenantId, cancellationToken);
                if (skill is not null && seen.Add(skill.Skill.Key))
                {
                    active.Add(skill);
                }
            }
        }

        var runKeys = await _skillActivationStore.GetActivatedSkillKeysAsync(runId, cancellationToken);
        foreach (var key in runKeys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (seen.Contains(key))
            {
                continue;
            }

            var (skill, _) = await EvaluateSkillAsync(agent, key, null, tenantId, cancellationToken);
            if (skill is not null && seen.Add(skill.Skill.Key))
            {
                active.Add(skill);
            }
        }

        return active;
    }

    /// <summary>
    /// The tool names the skills grant, in order and without repeats, each with its descriptor when the caller may be offered it
    /// (registry resolution and the exposure checks) or <c>null</c> when it may not.
    /// </summary>
    private async ValueTask<IReadOnlyList<(string Name, ToolDescriptor? Descriptor)>> ResolveSkillToolsAsync(
        AgentDefinition agent,
        IReadOnlyList<ActiveSkill> active,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var tools = new List<(string, ToolDescriptor?)>();
        foreach (var name in active.SelectMany(skill => skill.GrantedTools).Distinct())
        {
            var descriptor = await ResolveToolDescriptorAsync(agent, name, tenantId, cancellationToken);
            tools.Add((name, descriptor != null && await ShouldExposeToolAsync(descriptor, tenantId, userId, cancellationToken) ? descriptor : null));
        }

        return tools;
    }

    /// <summary>
    /// At the start of a run of a chat session: revalidates the skills earlier turns activated for this agent and removes from the
    /// session those that no longer qualify. Returns the <see cref="AgentRunEventType.SkillRestored"/> message and data, or
    /// <c>null</c> when there is nothing to report. Nothing is restored for a session of another user.
    /// </summary>
    private async ValueTask<(string Message, object Data)?> RestoreConversationSkillsAsync(
        AgentDefinition agent,
        string? sessionId,
        string userId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (agent.SkillBindings.Count == 0
            || _sessionStore is null
            || !Guid.TryParse(sessionId, out var parsedSessionId)
            || await _sessionStore.GetAsync(parsedSessionId, tenantId, cancellationToken) is not { } session
            || !SessionBelongsTo(session, userId))
        {
            return null;
        }

        var restored = new List<object>();
        var dropped = new List<object>();
        var droppedKeys = new List<string>();
        foreach (var entry in session.ActiveSkills.Where(entry => entry.AgentId.Value == agent.Id.Value))
        {
            var (skill, reason) = await EvaluateSkillAsync(agent, entry.SkillKey, entry, tenantId, cancellationToken);
            if (skill is null)
            {
                dropped.Add(new { skillKey = entry.SkillKey, reason });
                droppedKeys.Add(entry.SkillKey);
                continue;
            }

            var granted = skill.GrantedTools;
            var exposed = _toolRegistry is null
                ? []
                : (await ResolveSkillToolsAsync(agent, [skill], tenantId, userId, cancellationToken))
                    .Where(tool => tool.Descriptor is not null)
                    .Select(tool => tool.Name)
                    .ToHashSet(StringComparer.Ordinal);
            restored.Add(new
            {
                skillKey = skill.Skill.Key,
                version = skill.Skill.Version,
                grantedToolNames = granted,
                unavailableToolNames = granted.Where(name => !exposed.Contains(name)).ToArray()
            });
        }

        if (restored.Count == 0 && dropped.Count == 0)
        {
            return null;
        }

        if (droppedKeys.Count > 0)
        {
            await _sessionStore.RemoveActiveSkillsAsync(parsedSessionId, tenantId, agent.Id, droppedKeys, cancellationToken);
        }

        var message = dropped.Count == 0
            ? $"Restored {restored.Count} skill(s) active in this conversation."
            : $"Restored {restored.Count} skill(s) active in this conversation; dropped {dropped.Count} that no longer qualify.";
        return (message, new { restored, dropped });
    }

    /// <summary>
    /// The tool list for the next model round: every tool of the previous round that is still offered keeps its position
    /// (and takes its fresh definition), then the tools offered for the first time follow in their resolved order. A tool
    /// that is no longer offered is dropped. Providers that bind signed reasoning to the request prefix (Anthropic) refuse
    /// the earlier reasoning when the tools before the new messages are reordered.
    /// </summary>
    internal static IReadOnlyList<AIFunction> AppendOnlyTools(IReadOnlyList<AIFunction> previous, IReadOnlyList<AIFunction> current)
    {
        var currentByName = new Dictionary<string, AIFunction>(StringComparer.Ordinal);
        foreach (var function in current)
        {
            currentByName.TryAdd(function.Name, function);
        }

        var merged = new List<AIFunction>(current.Count);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in previous)
        {
            if (currentByName.TryGetValue(function.Name, out var fresh) && placed.Add(function.Name))
            {
                merged.Add(fresh);
            }
        }

        foreach (var function in current)
        {
            if (placed.Add(function.Name))
            {
                merged.Add(function);
            }
        }

        return merged;
    }

    /// <summary>
    /// The function name each delegation target is offered under. Two targets that normalise to the same name are told apart
    /// by the start of their ids, so the names are unique and provider-safe.
    /// </summary>
    private static IReadOnlyList<(AgentDefinition Target, string FunctionName)> NameDelegationFunctions(IReadOnlyList<AgentDefinition> targets)
    {
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        return targets
            .Select(target => (target, ToolFunctionName.MakeUnique(
                ToolFunctionName.Normalize("delegate_to_" + target.Name), usedNames, target.Id.Value.ToString("N"))))
            .ToList();
    }

    /// <summary>
    /// The agents <paramref name="agent"/> may delegate to for this caller: its explicit targets, its first-level agents or
    /// the discovered agents of the tenant, narrowed to enabled agents of the same tenant (or system-shared) that the caller
    /// is permitted to run. Shared by the model loop and by the external CLI bridge so both honour the same delegation edges.
    /// </summary>
    private async ValueTask<IReadOnlyList<AgentDefinition>> ResolveDelegationTargetsAsync(
        AgentDefinition agent,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var targetIds = agent.DelegationTargets.Distinct().ToList();
        if (agent.DelegationMode == AgentDelegationMode.FirstLevelAgents
            && _agentTopologyResolver is not null)
        {
            var snapshot = await _agentTopologyResolver.ResolveAsync(
                tenantId,
                userId,
                agent.Id,
                cancellationToken);
            targetIds = snapshot.FirstLevelAgents
                .Select(summary => summary.Id)
                .Distinct()
                .ToList();
        }
        else if (agent.AutoDelegateToAllAgents)
        {
            var discovered = (await _agentRegistry.ListAsync(tenantId, cancellationToken))
                .Where(candidate => candidate.IsEnabled && candidate.Id != agent.Id)
                .OrderByDescending(candidate => candidate.CreatedAt)
                .Select(candidate => candidate.Id)
                .Where(candidateId => !targetIds.Contains(candidateId))
                .Take(Math.Max(0, _runtimeLimits.MaxAutoDelegationTargets))
                .ToList();
            targetIds.AddRange(discovered);
        }

        var targets = new List<AgentDefinition>();
        foreach (var targetAgentId in targetIds)
        {
            var target = await _agentRegistry.GetAsync(targetAgentId, tenantId, null, cancellationToken);
            if (target is null
                || !target.IsEnabled
                || (!string.IsNullOrWhiteSpace(target.TenantId)
                    && !target.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (_contextOptions.ToolExposureMode == ToolExposureMode.PermittedOnly
                && !await CanRunDelegatedAgentAsync(target, tenantId, userId, cancellationToken))
            {
                continue;
            }

            targets.Add(target);
        }

        return targets;
    }

    /// <summary>
    /// Resolves the descriptor of a tool the way every call site must: the live registry decides, and
    /// the descriptor saved on the agent is only a fallback for names no registry knows. A tool that a
    /// registry knows but does not offer to this tenant (for example its module is disabled) resolves
    /// to nothing, so the saved snapshot cannot bring it back.
    /// </summary>
    private async ValueTask<ToolDescriptor?> ResolveToolDescriptorAsync(
        AgentDefinition agent,
        string name,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (_toolRegistry is not null)
        {
            var live = await _toolRegistry.GetDescriptorAsync(name, tenantId, cancellationToken);
            if (live is not null) return live;
            // Known to a registry but not available to this tenant: the snapshot must not bring it back.
            if (await _toolRegistry.GetDescriptorAsync(name, cancellationToken) is not null) return null;
        }

        return agent.Tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private async ValueTask<bool> ShouldExposeToolAsync(
        ToolDescriptor descriptor,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        if (_contextOptions.ToolExposureMode == ToolExposureMode.Always)
        {
            return true;
        }

        var context = new ToolInvocationContext(
            "tool-exposure",
            descriptor.Name,
            "{}",
            AgentRunId.Empty,
            tenantId)
        {
            UserId = userId
        };
        return await _toolExposurePolicy.CanExecuteToolAsync(
            descriptor,
            context,
            cancellationToken);
    }

    private async ValueTask<bool> CanRunDelegatedAgentAsync(
        AgentDefinition target,
        string tenantId,
        string userId,
        CancellationToken cancellationToken)
    {
        var context = new ToolInvocationContext(
            "tool-exposure",
            $"delegate_to_{target.Id.Value:N}",
            "{}",
            AgentRunId.Empty,
            tenantId)
        {
            UserId = userId
        };
        return await _toolExposurePolicy.CanRunAgentAsync(
            target,
            context,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task ApproveToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? decidedBy = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new ArgumentException("A tool call id is required.", nameof(toolCallId));
        }

        await EnsureDecisionCanBeTakenAsync(runId, tenantId, toolCallId, cancellationToken);
        await EnsureApproverIsAllowedAsync(runId, tenantId, toolCallId, decidedBy, cancellationToken);
        await DecideCliApprovalAsync(runId, tenantId, toolCallId, approve: true, decidedBy!, cancellationToken);
        var waited = await ApprovalWaitAsync(runId, tenantId, cancellationToken);
        if (await _runStore.TryDecideToolCallAsync(
                runId,
                tenantId,
                toolCallId,
                approved: true,
                cancellationToken: cancellationToken))
        {
            LariDiagnostics.RecordApprovalDecision(LariDiagnostics.ApprovalOutcomeApproved, waited);
            await RecordDecidedByAsync(runId, tenantId, decidedBy, cancellationToken);
            return;
        }

        // A decision is recorded only through the durable checkpoint. A run without one is not awaiting
        // a decision, so the decision is refused rather than held in this process.
        throw new InvalidOperationException($"Tool call '{toolCallId}' is not awaiting a decision.");
    }

    /// <inheritdoc />
    public async Task RejectToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? reason = null,
        string? decidedBy = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Lari.AI.Runtime.BackgroundActions.BackgroundActionService.EnsureReasonLength(reason);
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new ArgumentException("A tool call id is required.", nameof(toolCallId));
        }

        await EnsureDecisionCanBeTakenAsync(runId, tenantId, toolCallId, cancellationToken);
        await EnsureApproverIsAllowedAsync(runId, tenantId, toolCallId, decidedBy, cancellationToken);
        await DecideCliApprovalAsync(runId, tenantId, toolCallId, approve: false, decidedBy!, cancellationToken);
        var waited = await ApprovalWaitAsync(runId, tenantId, cancellationToken);
        if (await _runStore.TryDecideToolCallAsync(
                runId,
                tenantId,
                toolCallId,
                approved: false,
                reason,
                cancellationToken))
        {
            LariDiagnostics.RecordApprovalDecision(LariDiagnostics.ApprovalOutcomeRejected, waited);
            await RecordDecidedByAsync(runId, tenantId, decidedBy, cancellationToken);
            return;
        }

        throw new InvalidOperationException($"Tool call '{toolCallId}' is not awaiting a decision.");
    }

    /// <summary>
    /// How long the run has waited for its pending approval, from the checkpoint written when it paused (a resumed round keeps the
    /// first pause's time, so a second approval of the same round measures from the first). Null when it cannot be read; only the
    /// <c>lari.approval.wait_duration</c> metric uses it, so a failed read never blocks the decision.
    /// </summary>
    private async ValueTask<TimeSpan?> ApprovalWaitAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
            return run?.ToolCallCheckpoint?.CreatedAt is { } created ? DateTimeOffset.UtcNow - created : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// When the run waits on a CLI approval, records the decision on the approval record itself (the one the CLI's repeated
    /// request consumes). A retry after the record was already decided the same way goes on to the checkpoint; an approval that
    /// expired while the run waited ends the run, because nothing can be decided for it any more.
    /// </summary>
    private async ValueTask DecideCliApprovalAsync(
        AgentRunId runId, string tenantId, string toolCallId, bool approve, string decidedBy, CancellationToken cancellationToken)
    {
        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run?.ToolCallCheckpoint is not { CliApprovalId: { } approvalId } checkpoint
            || !string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal))
        {
            return;
        }

        if (_cliApprovals is null)
        {
            throw new InvalidOperationException("The run waits on a CLI approval and no approval store is available.");
        }

        if (await _cliApprovals.DecideAsync(approvalId, tenantId, approve, decidedBy, cancellationToken) is not null)
        {
            return;
        }

        var record = await FindCliApprovalAsync(tenantId, run.UserId, approvalId, cancellationToken);
        if (record?.State == (approve ? CliApprovalState.Approved : CliApprovalState.Rejected))
        {
            return;
        }

        if (record?.State is CliApprovalState.Expired or CliApprovalState.Revoked)
        {
            await EndRunAfterCliApprovalLostAsync(run, record.State);
            throw new InvalidOperationException(record.State == CliApprovalState.Expired
                ? "The approval expired before it was decided, so the run was ended."
                : "The approval was revoked, so the run was ended.");
        }

        throw new InvalidOperationException(record is null
            ? "The approval could not be found."
            : "The approval is no longer pending.");
    }

    /// <summary>
    /// Reads one approval of the run's owner (approvals are requested with the run's user, which narrows the listing). <c>null</c>
    /// means it was not found, which is not the same as expired: callers never end a run on a miss.
    /// </summary>
    private async ValueTask<CliApprovalRecord?> FindCliApprovalAsync(string tenantId, string? userId, Guid approvalId, CancellationToken cancellationToken)
        => _cliApprovals is null
            ? null
            : (await _cliApprovals.ListAsync(tenantId, string.IsNullOrEmpty(userId) ? null : userId, cancellationToken))
                .FirstOrDefault(record => record.Id == approvalId);

    /// <summary>
    /// Ends a run whose CLI approval expired or was revoked while it waited: one <c>RunFailed</c> event, and the parent that
    /// waits on it is told.
    /// </summary>
    private async ValueTask<AgentRunEvent?> EndRunAfterCliApprovalLostAsync(AgentRun run, CliApprovalState state)
    {
        try
        {
            await _runStore.UpdateStateAsync(run.Id, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForApproval);
        }
        catch (InvalidOperationException)
        {
            // Resumed, cancelled or ended by someone else first: nothing left to end here.
            return null;
        }

        var expired = state == CliApprovalState.Expired;
        var failed = await FinishAsync(
            run.Id, run.TenantId, AgentRunState.Failed, AgentRunEventType.RunFailed,
            expired ? "The approval expired before it was used, so the run was ended." : "The approval was revoked, so the run was ended.",
            expired ? "approval expired" : "approval revoked",
            data: new { reason = expired ? "approval_expired" : "approval_revoked" });
        if (run.ParentRunId is { } parentRunId)
        {
            await foreach (var _ in ResumeWaitingParentAsync(
                parentRunId, run.Id, AgentRunState.Failed, await ReadRunAnswerAsync(run.Id), run.TenantId, CancellationToken.None))
            {
            }
        }

        return failed;
    }

    /// <summary>
    /// Requires a named decider and enforces the requester-versus-approver rule for privileged tools: the
    /// user who started a run cannot approve that run's privileged tool calls. The rule is checked here, before
    /// the durable compare-and-set, so a refused decider never changes the run.
    /// </summary>
    private async Task EnsureApproverIsAllowedAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? decidedBy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(decidedBy))
        {
            throw new ArgumentException("The approver's identity is required.", nameof(decidedBy));
        }

        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        var checkpoint = run?.ToolCallCheckpoint;
        if (run is null
            || checkpoint?.WaitingForApprovalCallId is null
            || !string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal))
        {
            return;
        }

        var waitingToolName = checkpoint.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        // The live descriptor decides, resolved as the loop resolves it (registry first, case-insensitive,
        // and a tool from a registry or a skill is found even when the agent does not list it).
        var descriptor = agent is null || waitingToolName is null
            ? null
            : await ResolveToolDescriptorAsync(agent, waitingToolName, run.TenantId, cancellationToken);
        if (descriptor?.Risk == ToolRisk.Privileged
            && string.Equals(decidedBy, run.UserId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' is privileged and cannot be approved by the user who requested the run.");
        }
    }

    /// <summary>
    /// A decision can only name the call the run is paused on, and the run must still be resumable
    /// from this instance. A paused run with no durable history and no transcript in its checkpoint (one written by an earlier
    /// build) cannot be continued, so the decision is refused rather than recorded for a run that
    /// would then complete silently.
    /// </summary>
    private async Task EnsureDecisionCanBeTakenAsync(AgentRunId runId, string tenantId, string toolCallId, CancellationToken cancellationToken)
    {
        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run is { State: AgentRunState.WaitingForApproval, ToolCallCheckpoint.WaitingForApprovalCallId: not null }
            && !HasResumableTranscript(run))
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' cannot be decided: the run has no saved session and no saved transcript.");
        }
    }

    /// <summary>
    /// Stores the approver or decider on the pending call's checkpoint, so the resumed call can report
    /// who decided it. The decision itself is already recorded atomically by the run store.
    /// </summary>
    private async Task RecordDecidedByAsync(AgentRunId runId, string tenantId, string? decidedBy, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(decidedBy))
        {
            return;
        }

        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run?.ToolCallCheckpoint is { } checkpoint)
        {
            await _runStore.SetToolCallCheckpointAsync(
                runId,
                checkpoint with { ApprovalDecidedBy = decidedBy },
                cancellationToken);
        }
    }

    /// <summary>
    /// Whether the run can be continued: either its durable session history is available, or its checkpoint
    /// holds the transcript the run paused with.
    /// </summary>
    private bool HasResumableTranscript(AgentRun run)
        => (_messageStore is not null && !string.IsNullOrEmpty(run.SessionId) && Guid.TryParse(run.SessionId, out _))
            || !string.IsNullOrEmpty(run.ToolCallCheckpoint?.TranscriptJson);

    private static readonly System.Text.Json.JsonSerializerOptions TranscriptJsonOptions = AIJsonUtilities.DefaultOptions;

    /// <summary>
    /// Serializes the transcript a run without durable history keeps while it waits. A transcript over
    /// <see cref="RuntimeLimits.MaxPausedTranscriptBytes"/> ends the run as failed (the returned event), never pauses it.
    /// Only sizes are logged, never content.
    /// </summary>
    private async ValueTask<(string? Json, AgentRunEvent? Failure)> CapturePausedTranscriptAsync(
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
        AgentRunId runId,
        string tenantId)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(messages, TranscriptJsonOptions);
        var size = System.Text.Encoding.UTF8.GetByteCount(json);
        if (size <= _runtimeLimits.MaxPausedTranscriptBytes)
        {
            return (json, null);
        }

        _logger?.LogWarning(
            "Run {RunId} was not paused: its transcript is {Size} bytes and the limit is {Limit}.",
            runId.Value, size, _runtimeLimits.MaxPausedTranscriptBytes);
        var failure = await FinishAsync(
            runId,
            tenantId,
            AgentRunState.Failed,
            AgentRunEventType.RunFailed,
            "The run's transcript is too large to pause.",
            "The run's transcript is too large to pause.",
            data: new { reason = "paused_transcript_too_large", category = nameof(LariErrorCategory.InvalidRequest), size, limit = _runtimeLimits.MaxPausedTranscriptBytes });
        return (null, failure);
    }

    private static List<Microsoft.Extensions.AI.ChatMessage>? ReadPausedTranscript(string? json)
        => string.IsNullOrEmpty(json)
            ? null
            : System.Text.Json.JsonSerializer.Deserialize<List<Microsoft.Extensions.AI.ChatMessage>>(json, TranscriptJsonOptions);

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> ResumeAsync(
        AgentRunId runId,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run == null) throw new InvalidOperationException("Run not found.");
        if (run.State != AgentRunState.WaitingForApproval) throw new InvalidOperationException("Run is not waiting for approval.");
        if (run.ToolCallCheckpoint?.WaitingForDelegation is { } delegationWait)
        {
            // The run resumes by itself when the delegated child finishes (see CompleteResumedRunAsync).
            throw new InvalidOperationException(
                $"Run is waiting for its delegated child run '{delegationWait.ChildRunId.Value}' to finish. It resumes when that run completes.");
        }

        if (!HasResumableTranscript(run))
        {
            // without a session or a transcript held by this instance the paused call cannot be
            // continued. Fail explicitly and keep the run waiting, rather than completing it silently.
            throw new InvalidOperationException(
                "Run cannot be resumed: it has no saved session and no saved transcript (it was paused by an earlier build). The run remains waiting for approval.");
        }

        if (run.ToolCallCheckpoint?.CliPauseCount is not null)
        {
            // A CLI attempt cannot be suspended: it ended at the pause and the decision starts a new attempt on this run.
            await foreach (var evt in ResumeCliRunAsync(run, run.ToolCallCheckpoint, cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        var checkpoint = run.ToolCallCheckpoint;
        if (checkpoint is { WaitingForApprovalCallId: { Length: > 0 } pendingCallId, ApprovalGranted: null })
        {
            // No decision yet: the run stays paused and the approval request is repeated.
            await foreach (var evt in RepeatApprovalRequestAsync(run, checkpoint, pendingCallId, cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        // Same run-level wall-clock budget as RunAsync, from its own source so a timeout is told apart from a cancellation.
        using var timeoutCts = _runtimeLimits.MaxExecutionDuration > TimeSpan.Zero
            ? new CancellationTokenSource(_runtimeLimits.MaxExecutionDuration)
            : null;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts?.Token ?? CancellationToken.None);

        // A resume that is refused before it starts leaves the run waiting, so the agent is checked before the claim.
        var resumeAgent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        if (resumeAgent == null) throw new InvalidOperationException("Agent not found.");
        if (!resumeAgent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{resumeAgent.Name}' is disabled.");
        }
        if (!string.IsNullOrWhiteSpace(resumeAgent.TenantId)
            && !string.Equals(resumeAgent.TenantId, run.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Agent '{resumeAgent.Name}' is not available in tenant '{run.TenantId}'.");
        }

        // Claim the run before anything runs. Resume and cancel are exclusive: the caller that loses the
        // compare-and-set gets an InvalidOperationException (a conflict). The claim stays outside the supervisor,
        // which would otherwise fail the winner's run when the loser's exception reaches it.
        await _runStore.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForApproval);

        var resumeScope = RunLogScope.CreateState(runId.Value, run.SessionId, run.TenantId, run.UserId, run.AgentId.Value);
        await foreach (var evt in RunLogScope.Wrap(_logger, resumeScope, SuperviseAsync(
            ContinueRunAsync(run, checkpoint, "Resuming run after approval.", runCts.Token),
            runId,
            run.TenantId,
            cancellationToken,
            runCts.Token)))
        {
            yield return evt;
        }

        await foreach (var evt in CompleteResumedRunAsync(runId, run.TenantId, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Continues a run that paused for a CLI approval. An undecided approval repeats the request and keeps the run waiting; an
    /// approval that expired ends the run. Otherwise the run is claimed (WaitingForApproval to Running) and a new attempt runs
    /// through the same path as the first one (admission, caps, containment, hold and settlement), with the prompt that tells
    /// the CLI the decision. The attempt may pause again, up to <c>MaxApprovalPausesPerRun</c>.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ResumeCliRunAsync(
        AgentRun run,
        ToolCallCheckpoint checkpoint,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A run that waited for a delegated child continues once the child's result is on the checkpoint (it is resumed by
        // the hand-over); there is no approval of its own to check.
        if (checkpoint.CliApprovalId is not { } approvalId)
        {
            await foreach (var evt in ContinueCliRunAsync(run, checkpoint, DelegationResumePrompt(checkpoint), claimed: false, cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        var record = await FindCliApprovalAsync(run.TenantId, run.UserId, approvalId, cancellationToken);
        if (record?.State is CliApprovalState.Expired or CliApprovalState.Revoked)
        {
            if (await EndRunAfterCliApprovalLostAsync(run, record.State) is { } lost)
            {
                yield return lost;
            }

            yield break;
        }

        if (checkpoint.ApprovalGranted is null
            && record?.State is CliApprovalState.Approved or CliApprovalState.Rejected or CliApprovalState.Consumed
            && !string.IsNullOrEmpty(checkpoint.WaitingForApprovalCallId))
        {
            // The approval was decided outside the runtime (a decision on the record alone): follow it, so the run does not
            // wait for a decision that already exists.
            await _runStore.TryDecideToolCallAsync(
                run.Id, run.TenantId, checkpoint.WaitingForApprovalCallId, record!.State != CliApprovalState.Rejected, cancellationToken: cancellationToken);
            run = await _runStore.GetAsync(run.Id, run.TenantId, cancellationToken) ?? run;
            checkpoint = run.ToolCallCheckpoint ?? checkpoint;
        }

        if (checkpoint.ApprovalGranted is null)
        {
            // No decision yet: the run stays paused and the approval request is repeated.
            await foreach (var evt in RepeatApprovalRequestAsync(run, checkpoint, checkpoint.WaitingForApprovalCallId ?? approvalId.ToString("D"), cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        var summary = record?.Summary ?? "run the operation you asked for";
        var prompt = checkpoint.ApprovalGranted == true
            ? CliApprovalResumeText.Approved(summary)
            : CliApprovalResumeText.Rejected(summary, checkpoint.ApprovalReason);
        await foreach (var evt in ContinueCliRunAsync(run, checkpoint, prompt, claimed: false, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>The prompt for the attempt that follows a delegated child's result: what the child returned for the call that paused the run.</summary>
    private static string DelegationResumePrompt(ToolCallCheckpoint checkpoint)
    {
        var result = checkpoint.CompletedCalls.LastOrDefault()?.Response;
        return string.IsNullOrWhiteSpace(result)
            ? "The delegated agent has finished without a result. Continue with what you were doing."
            : $"The delegated agent has finished. Its result: {result}\n\nContinue with what you were doing.";
    }

    /// <summary>
    /// Starts the new attempt of a paused CLI run. <paramref name="claimed"/> says the caller already moved the run from
    /// WaitingForApproval to Running (the hand-over from a delegated child does); otherwise it is claimed here, so resume and
    /// cancel stay exclusive.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ContinueCliRunAsync(
        AgentRun run,
        ToolCallCheckpoint checkpoint,
        string prompt,
        bool claimed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");
        if (!agent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is disabled.");
        }
        if (!string.IsNullOrWhiteSpace(agent.TenantId)
            && !string.Equals(agent.TenantId, run.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is not available in tenant '{run.TenantId}'.");
        }

        using var timeoutCts = _runtimeLimits.MaxExecutionDuration > TimeSpan.Zero
            ? new CancellationTokenSource(_runtimeLimits.MaxExecutionDuration)
            : null;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts?.Token ?? CancellationToken.None);

        // Resume and cancel are exclusive: the caller that loses the compare-and-set gets an InvalidOperationException.
        if (!claimed)
        {
            await _runStore.UpdateStateAsync(run.Id, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForApproval);
        }

        var request = WithDelegationCorrelation(new AgentRunRequest(agent.Id, prompt)
        {
            SessionId = run.SessionId,
            UserId = run.UserId,
            TenantId = run.TenantId,
            ExecutionMode = run.ExecutionMode,
            ChatClientNameOverride = run.ResolvedChatClientName,
            ModelIdOverride = run.ResolvedModelId,
            RunId = run.Id.Value,
            AttachmentFileIds = run.AttachmentFileIds
        }, run);

        await foreach (var evt in SuperviseAsync(
            RunCoreAsync(request, runCts.Token, new CliResumeState(checkpoint.CliPauseCount ?? 0)),
            run.Id,
            run.TenantId,
            cancellationToken,
            runCts.Token))
        {
            yield return evt;
        }

        await foreach (var evt in CompleteResumedRunAsync(run.Id, run.TenantId, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Runs once a resumed run has stopped. A run that paused again has nothing to hand over yet. A run that
    /// finished, when it was a delegated child, hands its result to the parent that waits on it; the link to the
    /// parent is read from the stored run, so no node-local state is involved.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> CompleteResumedRunAsync(
        AgentRunId runId,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var run = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        if (run?.State == AgentRunState.WaitingForApproval)
        {
            yield break;
        }

        // The stored run carries the link to its parent, and the answer is read back from the child's event log,
        // so this works on any node, not only on the one that started the child.
        if (run?.ParentRunId is not { } parentRunId)
        {
            yield break;
        }

        await foreach (var evt in ResumeWaitingParentAsync(
            parentRunId,
            runId,
            run.State,
            await ReadRunAnswerAsync(runId),
            tenantId,
            cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Hands the result of a finished delegated child to the parent that waits on it, and resumes that parent
    /// with the result as the outcome of its delegation call. The parent is resumed only while it waits on this
    /// child. A parent that is still running takes the result when it records its pause; a parent that no longer
    /// waits on this child, or has ended, has no use for it.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ResumeWaitingParentAsync(
        AgentRunId parentRunId,
        AgentRunId childRunId,
        AgentRunState childStatus,
        string childAnswer,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The child's terminal state is stored before this method runs, and the parent records its pause before it
        // looks at the child's state, so one of the two sides always sees the other. When both do, the conditional
        // transition below lets exactly one of them continue the parent.
        var parent = await _runStore.GetAsync(parentRunId, tenantId, CancellationToken.None);
        if (parent is null || AgentRunTransitions.IsTerminal(parent.State))
        {
            yield break;
        }

        if (parent.State != AgentRunState.WaitingForApproval)
        {
            // Still running: the parent finds the child's terminal state when it records its pause.
            yield break;
        }

        if (parent.ToolCallCheckpoint?.WaitingForDelegation?.ChildRunId != childRunId)
        {
            // Waiting on something else, so this result is of no use to it.
            yield break;
        }

        if (!HasResumableTranscript(parent))
        {
            throw new InvalidOperationException(
                $"Run '{parentRunId.Value}' cannot continue with its delegated child's result: it has no saved session and no saved transcript. The run remains waiting.");
        }

        // Same exclusive claim as ResumeAsync, kept outside the supervisor and made before anything is written. A
        // lost claim means the parent's own run, a cancel or an approval got there first, and that side continues it.
        var claimed = true;
        try
        {
            await _runStore.UpdateStateAsync(
                parentRunId,
                AgentRunState.Running,
                CancellationToken.None,
                expectedFrom: AgentRunState.WaitingForApproval);
        }
        catch (InvalidOperationException)
        {
            claimed = false;
        }

        if (!claimed)
        {
            yield break;
        }

        var checkpoint = parent.ToolCallCheckpoint!;
        var wait = checkpoint.WaitingForDelegation!;
        var toolName = checkpoint.Calls.FirstOrDefault(call => call.CallId == wait.CallId)?.ToolName ?? string.Empty;
        var resumedCheckpoint = checkpoint with
        {
            CompletedCalls = [.. checkpoint.CompletedCalls, new ToolCallCheckpointResult(
                wait.CallId,
                toolName,
                DescribeDelegationResult(childStatus, childAnswer),
                IsError: childStatus is not AgentRunState.Completed)],
            WaitingForDelegation = null
        };
        // The child's token may already be cancelled, and the parent must still learn the result.
        await _runStore.SetToolCallCheckpointAsync(parentRunId, resumedCheckpoint, CancellationToken.None);

        if (_continuationDispatcher is not null)
        {
            // The parent continues as its own dispatch, with its own lease, heartbeat and token, instead of inside
            // this child's call. The claim only made the checkpoint write exclusive; it is handed back so the
            // dispatched ResumeAsync claims the run itself.
            await _runStore.UpdateStateAsync(
                parentRunId,
                AgentRunState.WaitingForApproval,
                CancellationToken.None,
                expectedFrom: AgentRunState.Running);
            await _continuationDispatcher.DispatchAsync(parentRunId, tenantId, CancellationToken.None);
            yield break;
        }

        // The parent runs with the child's token, so it has no time limit of its own here. A continuation that
        // fails ends the parent instead of leaving it running. A CLI parent continues with a new attempt.
        await foreach (var evt in SuperviseAsync(
            resumedCheckpoint.CliPauseCount is not null
                ? ContinueCliRunAsync(parent, resumedCheckpoint, DelegationResumePrompt(resumedCheckpoint), claimed: true, cancellationToken)
                : ContinueRunAsync(parent, resumedCheckpoint, "Resuming run after delegated child finished.", cancellationToken),
            parentRunId,
            tenantId,
            cancellationToken,
            cancellationToken))
        {
            yield return evt;
        }

        await foreach (var evt in CompleteResumedRunAsync(parentRunId, tenantId, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// The answer a run produced, rebuilt from its event log: the text of its own output deltas, up to its first
    /// terminal event. Used when this node did not keep the answer itself. The read is bounded, so a run that has
    /// no terminal event yet cannot hold the caller for ever.
    /// </summary>
    private async ValueTask<string> ReadRunAnswerAsync(AgentRunId runId)
    {
        var answer = new System.Text.StringBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await foreach (var evt in _runEventBus.SubscribeAsync(runId, afterSequence: null, timeout.Token))
            {
                if (evt.RunId == runId && evt.SourceRunId is null && evt.Type == AgentRunEventType.OutputDeltaProduced)
                {
                    answer.Append(evt.Message);
                }

                if (evt.RunId == runId && evt.Type is AgentRunEventType.RunCompleted
                    or AgentRunEventType.RunFailed
                    or AgentRunEventType.RunCancelled
                    or AgentRunEventType.BudgetExceeded
                    or AgentRunEventType.ContextLimitExceeded)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("Reading the answer of run {RunId} from its event log timed out.", runId.Value);
        }

        return answer.ToString();
    }

    /// <summary>The result a parent receives for its delegation call once the child has finished.</summary>
    private static string DescribeDelegationResult(AgentRunState status, string answer)
    {
        if (status == AgentRunState.Completed)
        {
            return answer;
        }

        return string.IsNullOrEmpty(answer)
            ? $"Delegation ended with status {status}."
            : $"Delegation ended with status {status}. {answer}";
    }

    /// <summary>
    /// Ends a run that is waiting for an approval as <c>Cancelled</c>. The paused call is dropped:
    /// the checkpoint, the decisions held for it and the transcript kept for it are discarded, so the
    /// run cannot be approved or resumed afterwards.
    /// </summary>
    public async Task CancelWaitingRunAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run == null) throw new InvalidOperationException("Run not found.");
        if (run.State != AgentRunState.WaitingForApproval) throw new InvalidOperationException("Run is not waiting for approval.");

        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");

        // Claim the run before anything is removed or written: an approval that resumes it at the same time
        // wins or loses here, never both.
        await _runStore.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForApproval);

        // A run that waits on a CLI approval takes the approval with it: a later decision on it is refused.
        if (run.ToolCallCheckpoint?.CliApprovalId is { } cliApprovalId && _cliApprovals is not null)
        {
            await _cliApprovals.RevokeAsync(cliApprovalId, run.TenantId, "run-cancelled", CancellationToken.None);
        }

        // FinishAsync records a result for every call of the paused round and then drops the checkpoint.
        await FinishAsync(
            runId,
            run.TenantId,
            AgentRunState.Cancelled,
            AgentRunEventType.RunCancelled,
            $"Run cancelled for agent '{agent.Name}' while waiting for approval.",
            "Cancellation requested while waiting for approval");

        if (run.ParentRunId is { } parentRunId)
        {
            // The parent waits on this run: it resumes with the cancellation as the outcome of its delegation call.
            await foreach (var _ in ResumeWaitingParentAsync(
                parentRunId,
                runId,
                AgentRunState.Cancelled,
                await ReadRunAnswerAsync(runId),
                run.TenantId,
                CancellationToken.None))
            {
            }
        }
    }

    /// <summary>
    /// Ends a run: the one place that writes a terminal state and publishes the terminal event. It never uses a
    /// caller's token, because the cancellation or timeout that ended the run must not stop the end from being
    /// recorded. The state is written before the event, so a subscriber that sees the terminal event can read
    /// the final state at once.
    /// </summary>
    /// <returns>
    /// The terminal event, or <c>null</c> when the run is missing, is already terminal (another path ended it first),
    /// has no legal way to reach a terminal state, or when <paramref name="publish"/> is <c>false</c> and the caller
    /// has already published its own event.
    /// </returns>
    internal async ValueTask<AgentRunEvent?> FinishAsync(
        AgentRunId runId,
        string tenantId,
        AgentRunState finalState,
        AgentRunEventType eventType,
        string message,
        string? errorMessage = null,
        object? data = null,
        bool publish = true,
        string? failureReason = null)
    {
        if (OwnershipOf(runId)?.IsLost == true)
        {
            // The lease was lost: another node may own and be running this run now, so this node ends nothing.
            _logger?.LogWarning("Run {RunId} is not ended here: this node lost its lease.", runId.Value);
            return null;
        }

        var run = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        if (run is null || AgentRunTransitions.IsTerminal(run.State))
        {
            return null;
        }

        if (!AgentRunTransitions.CanTransition(run.State, finalState))
        {
            // A state that cannot be reached from here (for example TimedOut for a run that never started) still
            // has to end the run, so it ends as failed.
            if (!AgentRunTransitions.CanTransition(run.State, AgentRunState.Failed))
            {
                _logger?.LogWarning(
                    "Run {RunId} cannot move from {State} to {FinalState} or to Failed; it was left as it is.",
                    runId.Value,
                    run.State,
                    finalState);
                return null;
            }

            finalState = AgentRunState.Failed;
            eventType = AgentRunEventType.RunFailed;
        }

        var ownership = OwnershipOf(runId);
        if (ownership is { FencingToken: not RunFencing.Unfenced }
            && !await _runStore.HeartbeatAsync(
                runId, DateTimeOffset.UtcNow, ownership.FencingToken, CancellationToken.None))
        {
            // Checked before the run's tool round and checkpoint are touched: a replaced worker leaves all of it alone.
            _logger?.LogWarning("Run {RunId} is not ended here: the run store holds a newer fencing token.", runId.Value);
            ownership.MarkLost();
            return null;
        }

        try
        {
            await PersistInterruptedRoundAsync(run);
        }
        catch (Exception ex)
        {
            // A history write must not prevent the run from ending.
            _logger?.LogWarning(ex, "Could not record the interrupted tool round of run {RunId}.", runId.Value);
        }

        await _runStore.SetToolCallCheckpointAsync(runId, null, CancellationToken.None);
        if (!await TryCompleteRunAsync(runId, finalState, errorMessage))
        {
            return null;
        }

        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, CancellationToken.None);
        LariDiagnostics.RecordRunOutcome(agent?.Name ?? run.AgentId.Value.ToString(), finalState.ToString().ToLowerInvariant());
        if (RunFailureReasons.Classify(finalState, eventType, failureReason, data) is { } reason)
        {
            LariDiagnostics.RunFailuresCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));
        }

        if (!publish)
        {
            return null;
        }

        // The terminal event draws from the run's shared counter too: a background action may have published on the stream meanwhile,
        // from another process when the allocator is shared.
        long terminalSequence;
        if (agent is not null)
        {
            terminalSequence = await (await SeqForAsync(runId, agent, run.TenantId, CancellationToken.None)).NextAsync();
        }
        else
        {
            var terminalCounter = RunSequenceLedger.Default.For(runId);
            terminalCounter.EnsureAtLeast(await _runEventBus.GetLastSequenceAsync(runId, CancellationToken.None));
            terminalSequence = terminalCounter.Next();
        }

        var terminalEvent = CreateEvent(runId, terminalSequence, eventType, message, run.TenantId) with { Data = data };
        if (eventType == AgentRunEventType.BudgetExceeded)
        {
            LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
        }

        try
        {
            return agent is null
                ? await PublishWithoutContextAsync(terminalEvent)
                : await PublishEventAsync(terminalEvent, CreateStoredRunContext(run, agent), CancellationToken.None);
        }
        catch (RunLeaseLostException)
        {
            // The bus refused the terminal event: another node owns the run, and this one ends nothing.
            return null;
        }
    }

    /// <summary>
    /// A run that ends inside a tool round has stored the assistant message with its calls but not the results.
    /// Stores one tool message with a result for every call of the round, so the session never holds an
    /// unanswered call.
    /// </summary>
    private async ValueTask PersistInterruptedRoundAsync(AgentRun run)
    {
        var checkpoint = run.ToolCallCheckpoint;
        if (checkpoint is not { Calls.Count: > 0 }
            || checkpoint.CliPauseCount is not null
            || _messageStore is null
            || !Guid.TryParse(run.SessionId, out var sessionId))
        {
            return;
        }

        var completed = checkpoint.CompletedCalls
            .GroupBy(result => result.CallId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Response, StringComparer.Ordinal);
        var contents = checkpoint.Calls
            .Select(call => (AIContent)new FunctionResultContent(
                call.CallId,
                completed.TryGetValue(call.CallId, out var response) ? response : ToolPairSanitizer.InterruptedResult))
            .ToList();
        await _messageStore.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Tool, DateTimeOffset.UtcNow)
            {
                TenantId = run.TenantId,
                AIContents = contents,
                RunId = run.Id.Value
            },
            CancellationToken.None);
    }

    private async ValueTask<AgentRunEvent> PublishWithoutContextAsync(AgentRunEvent runEvent)
    {
        await PublishFencedAsync(runEvent, CancellationToken.None);
        return runEvent;
    }

    /// <summary>
    /// Publishes an event of a run this node processes under a lease. The event carries the lease's fencing token
    /// (<see cref="RunOwnership.FencingToken"/>); a bus that holds a higher token for the run refuses it, and the refusal
    /// stops this worker: the ownership is marked lost, which cancels the processing loop, and
    /// <see cref="RunLeaseLostException"/> is thrown. Nothing is published then. A run without a fenced ownership (no
    /// lease, a lock service that issues no tokens, a delegated child run) is published as it always was.
    /// </summary>
    /// <summary>
    /// The ownership this call runs under: the one the orchestrator driving it set for its processing, when it is for this
    /// run, and otherwise the registry's.
    /// </summary>
    private RunOwnership? OwnershipOf(AgentRunId runId)
    {
        var current = RunOwnership.Current;
        return current is not null && current.Is(runId) ? current : _runOwnerships.For(runId);
    }

    private async ValueTask PublishFencedAsync(AgentRunEvent runEvent, CancellationToken cancellationToken)
    {
        var ownership = OwnershipOf(runEvent.RunId);
        if (ownership is null || ownership.FencingToken == RunFencing.Unfenced)
        {
            await _runEventBus.PublishAsync(runEvent, cancellationToken);
            return;
        }

        if (ownership.IsLost
            || !await _runEventBus.PublishAsync(runEvent, ownership.FencingToken, cancellationToken))
        {
            _logger?.LogWarning(
                "Run {RunId} event {EventType} was not published: this node no longer owns the run (fencing token {FencingToken}).",
                runEvent.RunId.Value,
                runEvent.Type,
                ownership.FencingToken);
            ownership.MarkLost();
            throw new RunLeaseLostException(runEvent.RunId);
        }
    }

    /// <summary>
    /// Ends the run in the store on behalf of this node's lease. <c>false</c> when the store refused it because a
    /// higher fencing token is recorded, in which case the ownership is marked lost and the run was left as it is.
    /// </summary>
    private async ValueTask<bool> TryCompleteRunAsync(AgentRunId runId, AgentRunState finalState, string? errorMessage)
    {
        var ownership = OwnershipOf(runId);
        var completion = new RunCompletion(runId, finalState, DateTimeOffset.UtcNow, errorMessage)
        {
            FencingToken = ownership?.FencingToken ?? RunFencing.Unfenced
        };
        if (await _runStore.CompleteAsync(completion, completion.FencingToken, CancellationToken.None))
        {
            return true;
        }

        _logger?.LogWarning(
            "Run {RunId} was not ended as {FinalState}: this node no longer owns the run (fencing token {FencingToken}).",
            runId.Value,
            finalState,
            completion.FencingToken);
        ownership?.MarkLost();
        return false;
    }

    /// <summary>
    /// The context a stored run is published under when no model loop is running for it: the agent,
    /// the request the run was started with, and its delegation correlation.
    /// </summary>
    private AgentExecutionContext CreateStoredRunContext(AgentRun run, AgentDefinition agent)
        => new(
            agent,
            WithDelegationCorrelation(
                new AgentRunRequest(agent.Id, run.Input) { SessionId = run.SessionId, UserId = run.UserId, TenantId = run.TenantId },
                run),
            run.Id,
            _runtimeLimits);

    /// <summary>Repeats the approval request of a run that is still waiting for its decision.</summary>
    private async IAsyncEnumerable<AgentRunEvent> RepeatApprovalRequestAsync(
        AgentRun run,
        ToolCallCheckpoint checkpoint,
        string pendingCallId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");
        var context = CreateStoredRunContext(run, agent);
        var pending = checkpoint.Calls.FirstOrDefault(call => call.CallId == pendingCallId);
        var toolName = pending?.ToolName ?? string.Empty;
        var cliSummary = checkpoint.CliApprovalId is { } cliId
            ? (await FindCliApprovalAsync(run.TenantId, run.UserId, cliId, cancellationToken))?.Summary
            : null;

        // The approver must see what will run, so the saved arguments travel with the repeated request.
        var seq = await SeqForAsync(run.Id, agent, run.TenantId, cancellationToken);
        var approvalEvent = CreateEvent(run.Id, await seq.NextAsync(), AgentRunEventType.ApprovalRequested,
            $"Tool '{toolName}' ({pendingCallId}) requires manual approval.", run.TenantId)
            with
        {
            Data = pending is null
                ? (object)new { toolCallId = pendingCallId, toolName }
                : checkpoint.CliApprovalId is not null
                    ? new { toolCallId = pendingCallId, toolName, summary = cliSummary, requiresApproval = true }
                    : new
                    {
                        toolCallId = pendingCallId,
                        toolName,
                        arguments = JsonSerializer.Deserialize<JsonElement>(
                            string.IsNullOrWhiteSpace(pending.ArgumentsJson) ? "{}" : pending.ArgumentsJson)
                    }
        };
        approvalEvent = await PublishEventAsync(approvalEvent, context, cancellationToken);
        yield return approvalEvent;
    }

    /// <summary>
    /// Continues a paused run from its checkpoint: loads the agent with the settings the run
    /// started with, emits the resume event, optionally records the delegation result for the
    /// paused call, and runs the model loop to its next pause or terminal state.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ContinueRunAsync(
        AgentRun run,
        ToolCallCheckpoint? checkpoint,
        string resumeReason,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var runId = run.Id;
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        if (agent == null) throw new InvalidOperationException("Agent not found.");
        if (!agent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is disabled.");
        }
        if (!string.IsNullOrWhiteSpace(agent.TenantId)
            && !string.Equals(agent.TenantId, run.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is not available in tenant '{run.TenantId}'.");
        }

        // Prefer settings captured when the run started. The fallback keeps
        // runs created before these fields existed resumable.
        var storedChatClientName = agent.ChatClientName;
        agent = agent with
        {
            ChatClientName = string.IsNullOrWhiteSpace(run.ResolvedChatClientName)
                ? agent.ChatClientName
                : run.ResolvedChatClientName,
            ModelId = string.IsNullOrWhiteSpace(run.ResolvedModelId)
                ? agent.ModelId
                : run.ResolvedModelId
        };
        agent = DropProviderOptionsOfOtherProvider(agent, storedChatClientName);

        var request = new AgentRunRequest(agent.Id, run.Input)
        {
            SessionId = run.SessionId,
            UserId = run.UserId,
            TenantId = run.TenantId,
            ExecutionMode = run.ExecutionMode,
            ChatClientNameOverride = run.ResolvedChatClientName,
            ModelIdOverride = run.ResolvedModelId
        };

        request = WithDelegationCorrelation(request, run);

        // A delegated child has no session of its own; it keeps reading the files of the session it descends from.
        if (run.RootRunId is { } rootRunId && string.IsNullOrEmpty(run.SessionId))
        {
            var rootRun = await _runStore.GetAsync(rootRunId, run.TenantId, cancellationToken);
            if (rootRun is { SessionId: { Length: > 0 } rootSession }
                && string.Equals(rootRun.UserId, run.UserId, StringComparison.Ordinal))
            {
                request = request with { WorkspaceSessionId = rootSession };
            }
        }

        var context = new AgentExecutionContext(agent, request, runId, _runtimeLimits);

        // The caller has already claimed the run (WaitingForApproval to Running), so the run is observable
        // as Running before AgentStarted is emitted, even when another node picks up the continuation.

        // Seed from the durable event log rather than starting at 0, so
        // replay ordering for subscribers survives a resume (possibly on a
        // different instance) instead of colliding with sequence numbers
        // already delivered before the pause.
        var seq = await SeqForAsync(runId, agent, run.TenantId, cancellationToken);
        var tenantId = run.TenantId;

        var resumedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.AgentStarted, resumeReason, tenantId);
        resumedEvent = await PublishEventAsync(resumedEvent, context, cancellationToken);
        yield return resumedEvent;

        var resumedResolution = await _chatClientProvider.ResolveClientAsync(
            agent.ChatClientName, tenantId, agent.ProviderOptions, cancellationToken);
        var chatClient = resumedResolution.Client
            ?? throw new InvalidOperationException(
                $"Chat client '{agent.ChatClientName}' is not registered.");

        using var resumedActivity = LariDiagnostics.StartResumedAgentRun(
            agent.Name,
            runId.Value.ToString(),
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId));
        if (await CreateProviderOptionsEventAsync(runId, seq, tenantId, agent, resumedResolution, resumedActivity) is { } resumedOptionsEvent)
        {
            resumedOptionsEvent = await PublishEventAsync(resumedOptionsEvent, context, cancellationToken);
            yield return resumedOptionsEvent;
        }

        // A resumed child run keeps reading the session it descends from, so its lines carry that session id.
        var resumedScope = RunLogScope.CreateState(
            runId.Value,
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId),
            tenantId,
            run.UserId,
            run.AgentId.Value);
        await foreach (var evt in RunLogScope.Wrap(_logger, resumedScope, LariDiagnostics.WithCurrentActivity(resumedActivity, RunModelLoopAsync(
            chatClient,
            context,
            runId,
            seq,
            tenantId,
            run.UserId,
            resumePendingToolCalls: true,
            resumeCheckpoint: checkpoint,
            cancellationToken: cancellationToken))))
        {
            yield return evt;
        }

        // RunModelLoopAsync owns terminal completion. In particular, a resumed
        // round can request a second approval; never overwrite that state with
        // Completed merely because the async iterator yielded control.
        var currentRun = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        if (currentRun?.State == AgentRunState.Running)
        {
            await TryCompleteRunAsync(runId, AgentRunState.Completed, errorMessage: null);
        }
    }

    /// <summary>
    /// A delegated child that is resumed or cancelled keeps the correlation it was started with, so
    /// its events stay attached to the delegation tree of the root run. The correlation is read from the stored
    /// run, so any node can resume or cancel the child.
    /// </summary>
    /// <summary>
    /// The agent's provider settings belong to the provider the agent stores. A run that uses another one (a caller override,
    /// a child inheriting its parent's provider) must not apply them: they were validated against a different module.
    /// </summary>
    private static AgentDefinition DropProviderOptionsOfOtherProvider(AgentDefinition agent, string storedChatClientName)
        => agent.ProviderOptions is { Count: > 0 }
            && !string.Equals(agent.ChatClientName, storedChatClientName, StringComparison.OrdinalIgnoreCase)
                ? agent with { ProviderOptions = null }
                : agent;

    /// <summary>
    /// Shows a run which provider settings of its agent took effect and which were ignored: the effective non-secret values on
    /// the run span (tag and one event per ignored setting) and one <see cref="AgentRunEventType.ModelRequestStarted"/> event
    /// that carries them in its data. Null, and nothing recorded, for an agent without provider options.
    /// </summary>
    private async ValueTask<AgentRunEvent?> CreateProviderOptionsEventAsync(
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        AgentDefinition agent,
        ChatClientResolution resolution,
        System.Diagnostics.Activity? activity)
    {
        if (!resolution.HasOptionDetails)
        {
            return null;
        }

        var applied = resolution.AppliedOptions ?? new Dictionary<string, string>();
        var ignored = resolution.IgnoredOptions ?? [];
        var description = AgentProviderOptions.Describe(applied);
        if (description.Length > 0)
        {
            activity?.SetTag("lari.provider.options", description);
        }

        foreach (var issue in ignored)
        {
            activity?.AddEvent(new System.Diagnostics.ActivityEvent(
                "lari.provider.option.ignored",
                tags: new System.Diagnostics.ActivityTagsCollection
                {
                    ["provider"] = agent.ChatClientName,
                    ["option"] = issue.Key,
                    ["reason"] = issue.Kind.ToString(),
                }));
            _logger?.LogWarning(
                "Agent provider setting ignored. RunId={RunId} Agent={AgentName} Provider={Provider} Setting={Setting} Reason={Reason}",
                runId.Value,
                agent.Name,
                agent.ChatClientName,
                issue.Key,
                issue.Kind.ToString());
        }

        var message = description.Length > 0
            ? $"Provider settings for this agent: {description}."
            : "Provider settings for this agent were not applied.";
        var providerOptionsEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ModelRequestStarted, message, tenantId);
        return providerOptionsEvent with
        {
            Data = new
            {
                reason = "provider_options",
                providerOptions = new SortedDictionary<string, string>(new Dictionary<string, string>(applied), StringComparer.Ordinal),
                ignored = ignored.Select(issue => new { option = issue.Key, reason = issue.Kind.ToString() }).ToArray(),
            }
        };
    }

    private static AgentRunRequest WithDelegationCorrelation(AgentRunRequest request, AgentRun run)
        => run.ParentRunId is null
            ? request
            : request with
            {
                RootRunId = run.RootRunId,
                ParentRunId = run.ParentRunId,
                DelegationDepth = run.DelegationDepth,
                DelegationChain = run.DelegationChain,
                ParentChatClientName = run.ParentChatClientName,
                ParentModelId = run.ParentModelId
            };

    /// <summary>The ids of the saved long messages named in <paramref name="contents"/> whose file no longer exists (null when none).</summary>
    private async Task<IReadOnlySet<string>?> FindExpiredLargeInputsAsync(
        IEnumerable<string?> contents,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (_largeInputStore is null) return null;
        HashSet<string>? expired = null;
        var checkedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in contents)
        {
            foreach (var fileId in LargeInputNotice.FileIds(content))
            {
                if (!checkedIds.Add(fileId)) continue;
                if (!await _largeInputStore.ExistsAsync(fileId, tenantId, userId, sessionId, cancellationToken))
                    (expired ??= new HashSet<string>(StringComparer.Ordinal)).Add(fileId);
            }
        }

        return expired;
    }

    /// <summary>The metadata that records which delivery the agent of this turn got, so the chat can badge it truthfully.</summary>
    private static Dictionary<string, string> LargeInputMetadata(string deliveredInput)
        => LargeInputNotice.FirstDelivery(deliveredInput) is { } delivery
            ? new Dictionary<string, string> { [LargeInputNotice.DeliveryMetadataKey] = delivery.ToString() }
            : new Dictionary<string, string>();

    /// <summary>
    /// The previous user message of the session, read from the history this run already loaded (no extra store call): the last
    /// plain user message, skipping recalled-memory blocks and tool results. Null when the run has no earlier user message.
    /// </summary>
    internal static string? PreviousUserInput(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Role != ChatRole.User
                || message.Contents.Any(content => content is FunctionResultContent))
            {
                continue;
            }

            var text = message.Text;
            if (string.IsNullOrWhiteSpace(text)
                || text.StartsWith(ContextBudgetManager.MemoryContextMarker, StringComparison.Ordinal))
            {
                continue;
            }

            return LargeInputNotice.PlainText(text);
        }

        return null;
    }

    /// <summary>The metadata of a stored recalled-memory block: its kind and the ids of the memories it was built from.</summary>
    private static Dictionary<string, string> RecalledMemoryMetadata(ChatMessage memoryMessage)
    {
        var metadata = new Dictionary<string, string> { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RecalledMemory };
        if (memoryMessage.AdditionalProperties?.TryGetValue(ChatMessageKinds.MemoryIdsKey, out var ids) == true
            && ids is string idsJson)
        {
            metadata[ChatMessageKinds.MemoryIdsKey] = idsJson;
        }

        return metadata;
    }

    /// <summary>
    /// A stored recalled-memory block is resent only while every memory it came from still exists. The answer per memory id is
    /// kept for the one history load, so a block repeated over many turns costs one lookup per memory.
    /// </summary>
    private async Task<bool> IsRecalledMemoryStillRecallableAsync(
        ChatMessageRecord block,
        string tenantId,
        Dictionary<string, bool> answers,
        CancellationToken cancellationToken)
    {
        if (_memoryContextInjector is null)
        {
            return true;
        }

        foreach (var memoryId in ChatMessageKinds.MemoryIds(block))
        {
            if (!answers.TryGetValue(memoryId, out var recallable))
            {
                recallable = await _memoryContextInjector.AreStillRecallableAsync(tenantId, [memoryId], cancellationToken);
                answers[memoryId] = recallable;
            }

            if (!recallable)
            {
                return false;
            }
        }

        return true;
    }

    private async IAsyncEnumerable<AgentRunEvent> RunModelLoopAsync(
        IChatClient chatClient,
        AgentExecutionContext context,
        AgentRunId runId,
        RunSequencer seq,
        string tenantId,
        string userId,
        bool resumePendingToolCalls,
        ToolCallCheckpoint? resumeCheckpoint,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = context.Agent;
        var request = context.Request;
        var messages = new List<Microsoft.Extensions.AI.ChatMessage>();

        Guid? sessionId = null;
        if (!string.IsNullOrEmpty(request.SessionId)
            && Guid.TryParse(request.SessionId, out var pid))
        {
            sessionId = pid;
        }

        var placeholderContext = new PlaceholderResolutionContext
        {
            RunId = runId,
            AgentId = agent.Id,
            AgentName = agent.Name,
            TenantId = tenantId,
            UserId = userId,
            SessionId = sessionId?.ToString() ?? string.Empty,
            Trust = PlaceholderTrust.OperatorTemplate
        };
        // User input and tool output are not operator-authored: they never expand secrets or configured placeholders.
        var untrustedPlaceholderContext = placeholderContext.WithTrust(PlaceholderTrust.Untrusted);

        var systemPrompt = agent.SystemPrompt;
        var modelMetadata = chatClient.GetService<ChatClientMetadata>();
        // The agent's own model decides the context window; the client only supplies the provider.
        var effectiveMetadata = string.IsNullOrWhiteSpace(agent.ModelId)
            ? modelMetadata
            : new ChatClientMetadata(modelMetadata?.ProviderName, modelMetadata?.ProviderUri, agent.ModelId);
        var contextBudget = _contextOptions.Resolve(effectiveMetadata);
        var tokenCounter = new ObservedTokenCounter(
            contextBudget.CreateTokenCounter(effectiveMetadata?.ProviderName, effectiveMetadata?.DefaultModelId),
            RecordTokenCountWork);
        // Per-run memo: each message is tokenized once instead of re-scanning
        // the whole transcript before every model call.
        var tokenLedger = new MessageTokenLedger(tokenCounter);
        var contextCompactor = ResolveContextCompactor(contextBudget);
        if (agent.KnowledgeBases.Count > 0)
        {
            var kbList = string.Join(", ", agent.KnowledgeBases);
            systemPrompt += $"\n\nAuthorized shared knowledge collections for this specialist: {kbList}. Prefer the collection that best matches the request, and use focused document follow-up when a broad result is not enough.";
        }
        systemPrompt = await _placeholderSubstitution.SubstituteAsync(systemPrompt, placeholderContext, cancellationToken);

        // Models sometimes emit a natural-language preamble such as
        // "I will delegate this" and then stop without producing the actual
        // function call. Make the protocol explicit for every agent that has
        // delegation functions available: the handoff only exists once the
        // delegate_to_* function is emitted and executed.
        // A chat session's earlier skill activations are revalidated and restored here, before the first model request, so the restored
        // tools are in the tool list from the start of the run: no mid-run change and no signed-thinking reset for them. A run that
        // resumes after a pause already did this.
        var skillsChangedAtStart = false;
        if (!resumePendingToolCalls
            && await RestoreConversationSkillsAsync(agent, sessionId?.ToString(), userId, tenantId, cancellationToken) is { } restoredSkills)
        {
            skillsChangedAtStart = true;
            var restoredEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.SkillRestored, restoredSkills.Message, tenantId)
                with { Data = restoredSkills.Data };
            restoredEvent = await PublishEventAsync(restoredEvent, context, cancellationToken);
            yield return restoredEvent;
        }

        var functions = await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId?.ToString(), cancellationToken);
        var estimatedToolSchemaTokens = ContextBudgetManager.EstimateToolTokens(
            functions,
            contextBudget.CharactersPerToken);
        var messageInputTokenBudget = Math.Max(
            128,
            contextBudget.InputTokenBudget - estimatedToolSchemaTokens);
        if (functions.OfType<DelegateAIFunction>().Any())
        {
            systemPrompt += """

            Delegation protocol: when a specialist should handle work, emit the matching
            handoff function call immediately. Do not only announce or describe that you
            will delegate; an announcement is not a delegation and must be followed by
            the actual handoff call in the same turn. Only describe a handoff as started
            after the call has been executed. The task argument must be self-contained:
            preserve relevant user-provided names, URLs, constraints, known facts, and
            expected deliverables. A generic placeholder label is not a valid handoff.
            """;
        }

        DebugLog(
            "Execution loop initialized. RunId={RunId} Agent={AgentName} ResumePendingToolCalls={ResumePendingToolCalls} MessageCount={MessageCount} FunctionCount={FunctionCount} Functions={Functions} Provider={Provider} Model={Model}",
            runId.Value,
            agent.Name,
            resumePendingToolCalls,
            messages.Count,
            functions.Count,
            string.Join(",", functions.Select(function => function.Name)),
            agent.ChatClientName,
            agent.ModelId);

        var durableHistory = sessionId.HasValue && _messageStore != null;

        // A run paused without durable history continues from the transcript its checkpoint kept when it paused.
        // The stored copy is dropped once it is read, so a second pause stores a fresh one.
        var retainedTranscript = resumePendingToolCalls && !durableHistory
            ? ReadPausedTranscript(resumeCheckpoint?.TranscriptJson)
            : null;
        if (retainedTranscript is not null)
        {
            messages.AddRange(retainedTranscript);
            await _runStore.SetToolCallCheckpointAsync(runId, resumeCheckpoint! with { TranscriptJson = null }, CancellationToken.None);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.System, systemPrompt));
            }

            if (durableHistory)
            {
                var history = await _messageStore!.GetHistoryAsync(
                    sessionId!.Value,
                    tenantId,
                    contextBudget.MaxHistoryMessages,
                    cancellationToken);
                var historyMessages = new List<ChatMessage>();
                // The history holds every long message in its canonical form (the file tools' notice); what this run's agent is told
                // about each one is decided here, from its tools and from whether the saved file still exists.
                var functionNames = functions.Select(function => function.Name).ToArray();
                var expiredFiles = await FindExpiredLargeInputsAsync(
                    history.Where(h => h.Role == ChatRole.User && h.AIContents.Count == 0).Select(h => h.Content),
                    tenantId, userId, sessionId!.Value.ToString(), cancellationToken);
                var recallableMemories = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var h in history)
                {
                    if (ChatMessageKinds.IsRecalledMemory(h)
                        && !await IsRecalledMemoryStillRecallableAsync(h, tenantId, recallableMemories, cancellationToken))
                    {
                        // The memory the block was built from is deleted: the block must not reach the model again.
                        continue;
                    }

                    if (h.AIContents.Count > 0)
                    {
                        historyMessages.Add(new ChatMessage(h.Role, h.AIContents.ToList()));
                    }
                    else if (ChatMessageKinds.IsRecalledMemory(h))
                    {
                        // Resent exactly as it was shown to the model.
                        historyMessages.Add(new ChatMessage(h.Role, h.Content));
                    }
                    else
                    {
                        var earlier = h.Role == ChatRole.User && h.Content is { } stored
                            ? LargeInputNotice.Adapt(stored, functionNames, expiredFiles)
                            : h.Content;
                        historyMessages.Add(new ChatMessage(h.Role, earlier));
                    }
                }

                // The loaded window is cut by record count, so it can start in the middle of a turn. Start on a
                // user message and repair tool calls that lost their result, which providers reject.
                var firstUser = historyMessages.FindIndex(message => message.Role == ChatRole.User);
                historyMessages = firstUser < 0 ? [] : historyMessages.GetRange(firstUser, historyMessages.Count - firstUser);
                historyMessages = SanitizeLoadedHistory(historyMessages, resumePendingToolCalls ? resumeCheckpoint : null);

                var tokensBeforeHistoryCompaction = tokenCounter.CountTokens(historyMessages);
                var compactedHistory = await contextCompactor.CompactAsync(
                    historyMessages,
                    contextBudget.MaxHistoryTokens,
                    contextBudget,
                    tokenCounter,
                    tenantId,
                    cancellationToken);
                if (tokenCounter.CountTokens(compactedHistory) < tokensBeforeHistoryCompaction)
                {
                    // The kept history now follows a summary instead of the earlier turns it was signed against.
                    ThinkingReplay.Reset(compactedHistory);
                    LariDiagnostics.RecordContextCompaction(reactive: false, CompactionStrategyLabel(contextBudget.Strategy));
                }

                if (skillsChangedAtStart)
                {
                    // The tool list of this run differs from the one the stored turns were signed against (skills restored, or dropped), so
                    // the signed reasoning of the history would fail the provider's prefix check. Only the text of the reasoning is kept.
                    ThinkingReplay.Reset(compactedHistory);
                }

                messages.AddRange(compactedHistory);
            }
        }

        // A run without a session/message store must still be resumable. The
        // durable checkpoint contains the model's exact tool round, so rebuild
        // a synthetic assistant message when history cannot provide it.
        if (resumePendingToolCalls && resumeCheckpoint is { Calls.Count: > 0 })
        {
            var checkpointCallIds = resumeCheckpoint.Calls
                .Select(call => call.CallId)
                .ToHashSet(StringComparer.Ordinal);
            var historyCallIds = messages
                .Where(message => message.Role == ChatRole.Assistant)
                .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
                .Select(call => call.CallId)
                .ToHashSet(StringComparer.Ordinal);
            if (!checkpointCallIds.IsSubsetOf(historyCallIds))
            {
                var assistantMessage = new ChatMessage(ChatRole.Assistant, string.Empty);
                foreach (var call in resumeCheckpoint.Calls)
                {
                    assistantMessage.Contents.Add(ToFunctionCallContent(call));
                }

                messages.Add(assistantMessage);
            }
        }

        if (!resumePendingToolCalls)
        {
            var userInput = await _placeholderSubstitution.SubstituteAsync(request.Input, untrustedPlaceholderContext, cancellationToken);

            // The history keeps the canonical notice (the file tools' form); this run's model is told what its own tools allow: an
            // agent with no file tool learns that only the preview reached it, and a later turn with another agent starts from the
            // same canonical notice again.
            var canonicalInput = LargeInputNotice.Canonicalize(userInput);
            userInput = LargeInputNotice.Adapt(userInput, functions.Select(function => function.Name).ToArray());

            if (_memoryContextInjector is not null)
            {
                var memoryMessage = await _memoryContextInjector.BuildMemoryContextAsync(
                    tenantId,
                    userId,
                    // Memory is looked up with what the person wrote at the start, not with the notice boilerplate.
                    LargeInputNotice.PlainText(userInput),
                    sessionId?.ToString(),
                    agent.Id,
                    cancellationToken,
                    previousUserInput: PreviousUserInput(messages));
                if (memoryMessage is not null)
                {
                    messages.Add(memoryMessage);

                    // Stored with the turn, before the user message: a provider that signs reasoning against the prefix
                    // (Anthropic) needs the next round and the next turn to resend exactly the block this turn was answered with.
                    if (sessionId.HasValue && _messageStore != null)
                    {
                        await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                        {
                            TenantId = tenantId,
                            Content = memoryMessage.Text,
                            Metadata = RecalledMemoryMetadata(memoryMessage),
                            RunId = runId.Value
                        }, cancellationToken);
                    }
                }
            }

            messages.Add(new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, userInput));

            // Save User Message
            if (sessionId.HasValue && _messageStore != null)
            {
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.User, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    Content = canonicalInput,
                    Metadata = LargeInputMetadata(userInput),
                    RunId = runId.Value
                }, cancellationToken);
            }
        }

        // Compaction is only needed when the transcript exceeds the budget.
        // Under budget every compactor returns the same messages, so skipping
        // the call changes nothing the model receives.
        if (tokenLedger.CountTokens(messages) > Math.Max(128, messageInputTokenBudget))
        {
            var tokensBeforeInitialCompaction = tokenLedger.CountTokens(messages);
            messages = (await contextCompactor.CompactAsync(
                messages,
                messageInputTokenBudget,
                contextBudget,
                tokenCounter,
                tenantId,
                cancellationToken)).ToList();
            if (tokenLedger.CountTokens(messages) < tokensBeforeInitialCompaction)
            {
                // A history that compacted once compacts again; its signed thinking blocks are bound to the old prefix.
                ThinkingReplay.Reset(messages);
                LariDiagnostics.RecordContextCompaction(reactive: false, CompactionStrategyLabel(contextBudget.Strategy));
            }
        }

        var chatOptions = new ChatOptions
        {
            ModelId = string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId,
            Temperature = agent.Temperature,
            TopP = agent.TopP,
            TopK = agent.TopK,
            MaxOutputTokens = agent.MaxOutputTokens is { } configuredOutputTokens
                ? Math.Min(configuredOutputTokens, contextBudget.ReservedOutputTokens)
                : contextBudget.ReservedOutputTokens,
            Tools = functions.Count > 0 ? functions.Cast<AITool>().ToList() : null,
            // null (the default) sends no Reasoning block, preserving today's
            // request shape/cost for agents that don't opt in.
            Reasoning = agent.ReasoningEffort is null && agent.ReasoningOutput is null
                ? null
                : new ReasoningOptions { Effort = agent.ReasoningEffort, Output = agent.ReasoningOutput }
        };

        // A response schema is the only thing that adds a response format; an agent without one sends exactly what it
        // sent before. The strictness flag travels as an option because the abstraction has no member for it.
        JsonNode? responseSchemaNode = null;
        if (agent.ResponseSchema is { } responseSchema)
        {
            var schemaProblem = responseSchema.Validate();
            if (schemaProblem is not null)
            {
                var invalidSchema = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    $"Agent '{agent.Name}' has an unusable response schema: {schemaProblem}",
                    "response_schema_invalid",
                    data: new { reason = "response_schema_invalid", code = "response_schema_invalid" });
                if (invalidSchema is not null)
                {
                    yield return invalidSchema;
                }

                yield break;
            }

            responseSchemaNode = JsonNode.Parse(responseSchema.SchemaJson);
            chatOptions.ResponseFormat = ChatResponseFormat.ForJsonSchema(
                JsonSerializer.Deserialize<JsonElement>(responseSchema.SchemaJson),
                responseSchema.Name);
            chatOptions.AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [StructuredOutputErrors.StrictOptionKey] = responseSchema.Strict
            };
        }

        // Run-wide loop budgets. A resumed run continues the counts it had when it paused, so
        // MaxIterations, MaxToolCalls and MaxChildAgents hold across approval rounds.
        var loopCount = resumeCheckpoint?.IterationCount ?? 0;
        var totalToolCalls = resumeCheckpoint?.ToolCallCount ?? 0;
        var totalDelegations = resumeCheckpoint?.DelegationCount ?? 0;
        var skipModelCall = resumePendingToolCalls;
        var delegateFunctionsByName = functions
            .OfType<DelegateAIFunction>()
            .ToDictionary(function => function.Name, StringComparer.Ordinal);
        // Bounds compaction retries across the whole run (not per
        // iteration): a provider that keeps rejecting the prompt must not
        // be retried indefinitely.
        var compactionRetries = 0;

        // The text of the model's last response (the one that asked for no tool): the final response of the run.
        var finalOutput = "";

        while (loopCount < _runtimeLimits.MaxIterations)
        {
            if (cancellationToken.IsCancellationRequested) break;

            var isResumingCheckpointedRound =
                skipModelCall && resumeCheckpoint is not null;

            var toolCalls = new List<FunctionCallContent>();
            string fullContent = "";
            string reasoningText = "";
            var reasoningProtectedData = new List<string>();
            UsageDetails? usage = null;
            string? responseModelId = null;
            string? resolvedServiceTier = null;

            if (!skipModelCall)
            {
                DebugLog(
                    "Model request starting. RunId={RunId} Agent={AgentName} Iteration={Iteration} MessageCount={MessageCount} FunctionCount={FunctionCount} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                    runId.Value,
                    agent.Name,
                    loopCount + 1,
                    messages.Count,
                    functions.Count,
                    totalToolCalls,
                    totalDelegations);

                // Proactive trigger: target CompactionTriggerRatio of the
                // budget, not the hard cap, so a summarizing compactor has
                // room to work with rather than being forced into a
                // last-message-only truncation right at the edge.
                var tokensBeforeProactive = tokenLedger.CountTokens(messages);
                var messageCountBeforeProactive = messages.Count;
                var proactiveTrigger = Math.Max(
                    128,
                    (int)(messageInputTokenBudget * contextBudget.CompactionTriggerRatio));
                // A pass that fires compacts to the lower target (hysteresis), so the next rounds append without
                // compacting again and the request prefix changes once, not on every round.
                var proactiveTarget = Math.Max(
                    128,
                    (int)(messageInputTokenBudget * contextBudget.CompactionTargetRatio));
                var tokensAfterProactive = tokensBeforeProactive;
                // Compact only when the transcript is over the proactive target.
                // Under it, the compactor would return the same messages, so the
                // call (and its full-transcript scan) is skipped.
                if (tokensBeforeProactive > proactiveTrigger)
                {
                    // A summarising compactor makes a model call; it is billed to this run's user, session and agent.
                    using (ModelCallUsageScope.Begin(new ModelCallAttribution(
                        tenantId, userId, sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(), runId.Value.ToString(), agent.Id.Value.ToString(), "context",
                        RootRunId: request.RootRunId?.Value.ToString(), AgentName: agent.Name)))
                    {
                        messages = (await contextCompactor.CompactAsync(
                            messages,
                            proactiveTarget,
                            contextBudget,
                            tokenCounter,
                            tenantId,
                            cancellationToken)).ToList();
                    }
                    tokensAfterProactive = tokenLedger.CountTokens(messages);
                    // The rewrite changed the prefix every signed thinking block was bound to.
                    ThinkingReplay.Reset(messages);
                    LariDiagnostics.RecordContextCompaction(reactive: false, CompactionStrategyLabel(contextBudget.Strategy));
                }

                if (tokensAfterProactive < tokensBeforeProactive)
                {
                    var proactiveEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ContextCompacted,
                        $"Context compacted proactively: {tokensBeforeProactive} -> {tokensAfterProactive} tokens.",
                        tenantId)
                        with
                    {
                        Data = new ContextCompactionRecorded(
                            tokensBeforeProactive,
                            tokensAfterProactive,
                            DroppedMessageCount: Math.Max(0, messageCountBeforeProactive - messages.Count),
                            contextBudget.Strategy,
                            Reactive: false)
                    };
                    proactiveEvent = await PublishEventAsync(proactiveEvent, context, cancellationToken);
                    yield return proactiveEvent;
                }

                // A provider can still reject the prompt even after
                // proactive compaction (the token counter is an estimate;
                // the provider also charges for tool schemas and its own
                // formatting overhead). Enumerate manually — rather than
                // `await foreach` — because a `yield return` cannot appear
                // inside a try block that has a catch clause, and retrying
                // requires catching the provider's exception around
                // MoveNextAsync without wrapping the deltas' yield return.
                // Holds the input tokens this call is about to send before the call is made, so parallel calls cannot
                // together exceed a token budget. Output tokens are only known after the call and are committed
                // by the usage store as before. The hold is released on every path that leaves the call, in the finally below.
                BudgetReservation? budgetHold = null;
                LariException? holdBreach = null;
                if (_budgetService is not null && !string.IsNullOrEmpty(tenantId))
                {
                    try
                    {
                        // An unpriced model under a cost budget would count as free: with the Block policy the call is
                        // refused before it is sent. Without a cost budget nothing is blocked.
                        if (_billingOptions.UnpricedModelPolicy == UnpricedModelPolicy.Block
                            && _pricingService is not null
                            && (await _budgetService.GetStatusesAsync(tenantId, cancellationToken))
                                .Any(status => status.Budget.LimitType == BudgetLimitType.Currency))
                        {
                            var blockProvider = modelMetadata?.ProviderName ?? "unknown";
                            var blockModel = (string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId)
                                ?? modelMetadata?.DefaultModelId
                                ?? "unknown";
                            if (await _pricingService.GetPricingAsync(blockProvider, blockModel, cancellationToken) is null)
                            {
                                throw new LariException(
                                    LariErrorCategory.BudgetExceeded,
                                    $"Model {blockModel} has no price and a cost budget applies; add a price (Modules:{blockProvider}:Pricing:{blockModel}) or set Lari:Billing:UnpricedModelPolicy to Warn.");
                            }
                        }

                        // A conversation that is already over its per-conversation limit pays for no further call:
                        // only usage that is already recorded can refuse it.
                        if (sessionId.HasValue && _sessionStore is not null
                            && await _sessionStore.GetAsync(sessionId.Value, tenantId, cancellationToken) is { } cachedBeforeCall)
                        {
                            await _budgetService.ValidateConversationUsageAsync(
                                tenantId,
                                string.IsNullOrEmpty(userId) ? null : userId,
                                agent.Id.Value.ToString(),
                                cachedBeforeCall.TotalUsage.TotalProcessedTokens + cachedBeforeCall.EmbeddingTokens,
                                cancellationToken);
                        }

                        budgetHold = await _budgetService.ReserveTokensAsync(
                            tenantId,
                            string.IsNullOrEmpty(userId) ? null : userId,
                            agent.Id.Value.ToString(),
                            // What the call can cost, not only what it sends: the messages, the tool schemas the provider counts against
                            // the same window, and the output the agent may produce (its cap, 0 when it has none). The budget stays exact
                            // because the committed usage is the actual one; the pre-flight estimate of the admin screen uses the same parts.
                            tokenCounter.CountTokens(messages) + estimatedToolSchemaTokens + (agent.MaxOutputTokens ?? 0),
                            cancellationToken);
                    }
                    catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                    {
                        holdBreach = ex;
                    }
                }

                if (holdBreach is not null)
                {
                    // Same outcome as a breach of the per-conversation limit: the run ends before the call is made.
                    var holdExceeded = await FinishAsync(
                        runId, tenantId, AgentRunState.Failed, AgentRunEventType.BudgetExceeded, holdBreach.Message, holdBreach.Message);
                    if (holdExceeded is not null)
                    {
                        yield return holdExceeded;
                    }

                    yield break;
                }

                // One release on every path that leaves the call. The hold stays until the usage is on the ledger,
                // so a parallel call never sees a budget that is spent but neither held nor recorded. A row that only reached the
                // outbox cannot be read by a budget check yet, so its hold is kept until it lapses.
                var budgetReleaseMode = BudgetReleaseMode.Committed;
                try
                {
                    Exception? contextLimitException = null;
                    // A stream that fails after the provider reported usage still has to bill that usage; the failure is
                    // rethrown once the usage is on the ledger.
                    ExceptionDispatchInfo? streamFailure = null;
                    var usagePartial = false;
                    using var modelCall = _modelTelemetry.StartCall(
                        System.Diagnostics.Activity.Current, // the run span: WithCurrentActivity makes it current for each step of this loop
                        modelMetadata?.ProviderName ?? agent.ChatClientName,
                        string.IsNullOrWhiteSpace(agent.ModelId) ? modelMetadata?.DefaultModelId : agent.ModelId,
                        agent.Name,
                        tenantId,
                        streaming: true,
                        input: _modelTelemetry.Options.CaptureContent ? messages : null,
                        sessionId: LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId));
                    // One linked source per model call: it fires when the provider stays silent for the idle timeout
                    // (armed before each read, disarmed once the chunk arrived) and never when the caller cancels.
                    using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var idleTimeout = _runtimeLimits.ModelStreamIdleTimeout;
                    var streamToken = idleCancellation.Token;
                    var enumerator = chatClient
                        .GetStreamingResponseAsync(messages, chatOptions, streamToken)
                        .GetAsyncEnumerator(streamToken);
                    try
                    {
                        while (true)
                        {
                            var hasNext = false;
                            AgentRunEvent? reactiveCompactionEvent = null;
                            try
                            {
                                if (idleTimeout > TimeSpan.Zero)
                                {
                                    idleCancellation.CancelAfter(idleTimeout);
                                }

                                try
                                {
                                    hasNext = await enumerator.MoveNextAsync();
                                }
                                catch (OperationCanceledException) when (
                                    idleCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                                {
                                    throw new TimeoutException(
                                        $"The model did not answer for {idleTimeout.TotalSeconds:0.###} seconds.");
                                }
                                finally
                                {
                                    if (idleTimeout > TimeSpan.Zero)
                                    {
                                        idleCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                                    }
                                }
                            }
                            catch (Exception ex) when (
                                fullContent.Length == 0
                                && toolCalls.Count == 0
                                && _contextLengthExceededDetector.IsContextLengthExceeded(ex))
                            {
                                // Nothing from this attempt has been streamed to
                                // the caller yet, so it is safe to discard the
                                // attempt and retry with a tighter budget. The
                                // event itself is yielded below, outside this
                                // catch — `yield return` cannot appear inside a
                                // catch clause.
                                if (compactionRetries >= _runtimeLimits.MaxContextCompactionRetries)
                                {
                                    contextLimitException = ex;
                                    break;
                                }

                                compactionRetries++;
                                responseModelId = null;
                                resolvedServiceTier = null;
                                modelCall.RecordRetry();
                                var tokensBeforeReactive = tokenCounter.CountTokens(messages);
                                var messageCountBeforeReactive = messages.Count;
                                var tighterTarget = Math.Max(128, (int)(messageInputTokenBudget * 0.7));
                                using (ModelCallUsageScope.Begin(new ModelCallAttribution(
                                    tenantId, userId, sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(), runId.Value.ToString(), agent.Id.Value.ToString(), "context",
                        RootRunId: request.RootRunId?.Value.ToString(), AgentName: agent.Name)))
                                {
                                    messages = (await contextCompactor.CompactAsync(
                                        messages,
                                        tighterTarget,
                                        contextBudget,
                                        tokenCounter,
                                        tenantId,
                                        cancellationToken)).ToList();
                                }
                                var tokensAfterReactive = tokenCounter.CountTokens(messages);
                                ThinkingReplay.Reset(messages);
                                LariDiagnostics.RecordContextCompaction(reactive: true, CompactionStrategyLabel(contextBudget.Strategy));

                                await enumerator.DisposeAsync();
                                enumerator = chatClient
                                    .GetStreamingResponseAsync(messages, chatOptions, streamToken)
                                    .GetAsyncEnumerator(streamToken);

                                var builtEvent = CreateEvent(
                                    runId,
                                    await seq.NextAsync(),
                                    AgentRunEventType.ContextCompacted,
                                    $"Context compacted after a provider context-length error (attempt {compactionRetries}/{_runtimeLimits.MaxContextCompactionRetries}): {tokensBeforeReactive} -> {tokensAfterReactive} tokens.",
                                    tenantId)
                                    with
                                {
                                    Data = new ContextCompactionRecorded(
                                        tokensBeforeReactive,
                                        tokensAfterReactive,
                                        DroppedMessageCount: Math.Max(0, messageCountBeforeReactive - messages.Count),
                                        contextBudget.Strategy,
                                        Reactive: true)
                                };
                                reactiveCompactionEvent = await PublishEventAsync(builtEvent, context, cancellationToken);
                            }
                            catch (Exception exception)
                            {
                                // The one log entry for this failure (the run end and the background dispatch skip a marked exception).
                                LogRunFailureOnce(
                                    exception,
                                    "Model stream failed. RunId={RunId} Agent={AgentName} Iteration={Iteration} OutputCharacters={OutputCharacters} ToolCalls={ToolCallCount}",
                                    runId.Value,
                                    agent.Name,
                                    loopCount + 1,
                                    fullContent.Length,
                                    toolCalls.Count);
                                // A provider failure (for example a 402 for its own credits, mapped to BudgetExceeded) published no event of its own.
                                exception.Data[ModelStreamFailureKey] = true;
                                streamFailure = ExceptionDispatchInfo.Capture(exception);
                                modelCall.Fail(exception);
                                break;
                            }

                            if (reactiveCompactionEvent is not null)
                            {
                                yield return reactiveCompactionEvent;
                                continue;
                            }

                            if (!hasNext)
                            {
                                break;
                            }

                            if (cancellationToken.IsCancellationRequested)
                            {
                                modelCall.MarkCancelled();
                                // Usage the provider already reported is billed whether or not the run was cancelled.
                                foreach (var pendingContent in enumerator.Current.Contents)
                                {
                                    if (pendingContent is UsageContent pendingUsage)
                                    {
                                        usage = pendingUsage.Details;
                                        // The tier rides on the same update as the usage: a cancelled priority call is billed at the priority price.
                                        resolvedServiceTier = PricingServiceTiers.Read(enumerator.Current.AdditionalProperties) ?? resolvedServiceTier;
                                        usagePartial = IsPartialUsage(enumerator.Current, pendingUsage);
                                    }
                                }

                                break;
                            }

                            var update = enumerator.Current;
                            modelCall.OnUpdate(update);
                            responseModelId ??= update.ModelId;
                            resolvedServiceTier = PricingServiceTiers.Read(update.AdditionalProperties) ?? resolvedServiceTier;
                            if (update.Text is { Length: > 0 })
                            {
                                fullContent += update.Text;
                                DebugLog(
                                    "Output delta received. RunId={RunId} Agent={AgentName} Iteration={Iteration} DeltaCharacters={DeltaCharacters} TotalOutputCharacters={TotalOutputCharacters}",
                                    runId.Value,
                                    context.Agent.Name,
                                    loopCount + 1,
                                    update.Text.Length,
                                    fullContent.Length);
                                var deltaEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.OutputDeltaProduced, update.Text, tenantId)
                                    with
                                { Data = update.Text };
                                deltaEvent = await PublishEventAsync(deltaEvent, context, cancellationToken);
                                yield return deltaEvent;
                            }

                            foreach (var content in update.Contents)
                            {
                                if (content is FunctionCallContent toolCall)
                                {
                                    toolCalls.Add(toolCall);
                                }
                                else if (content is UsageContent usageContent)
                                {
                                    usage = usageContent.Details;
                                    usagePartial = IsPartialUsage(update, usageContent);
                                }
                                else if (content is TextReasoningContent reasoning)
                                {
                                    if (!string.IsNullOrEmpty(reasoning.ProtectedData))
                                    {
                                        reasoningProtectedData.Add(reasoning.ProtectedData);
                                    }

                                    if (reasoning.Text is { Length: > 0 })
                                    {
                                        reasoningText += reasoning.Text;
                                        // ProtectedData is the provider's opaque, signed
                                        // reasoning blob — it is accumulated onto the
                                        // final assistant message for provider
                                        // round-trip (see below) but must never be
                                        // published on the event stream.
                                        var reasoningEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ReasoningDeltaProduced, reasoning.Text, tenantId)
                                            with
                                        { Data = reasoning.Text };
                                        reasoningEvent = await PublishEventAsync(reasoningEvent, context, cancellationToken);
                                        yield return reasoningEvent;
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        await enumerator.DisposeAsync();
                    }

                    modelCall.StreamEnded();
                    modelCall.CaptureOutput(fullContent);

                    if (contextLimitException is not null)
                    {
                        modelCall.Fail(contextLimitException);
                        var limitMessage =
                            $"The assembled prompt exceeded the model's context window after {compactionRetries} compaction attempt(s): {contextLimitException.Message}";
                        var limitEvent = await FinishAsync(
                            runId, tenantId, AgentRunState.Failed, AgentRunEventType.ContextLimitExceeded, limitMessage, limitMessage);
                        if (limitEvent is not null)
                        {
                            yield return limitEvent;
                        }

                        yield break;
                    }

                    DebugLog(
                        "Model response received. RunId={RunId} Agent={AgentName} Iteration={Iteration} OutputCharacters={OutputCharacters} ReasoningCharacters={ReasoningCharacters} ToolCallCount={ToolCallCount} ToolCalls={ToolCalls} UsagePresent={UsagePresent}",
                        runId.Value,
                        agent.Name,
                        loopCount + 1,
                        fullContent.Length,
                        reasoningText.Length,
                        toolCalls.Count,
                        string.Join(",", toolCalls.Select(toolCall => $"{toolCall.Name}:{toolCall.CallId}")),
                        usage is not null);

                    // Capture the assistant message. Ids are made unique first, so the message, the checkpoint
                    // and the results all carry the same ones.
                    if (streamFailure is null)
                    {
                        toolCalls = NormalizeToolCallIds(toolCalls, loopCount);
                        var assistantMessage = new ChatMessage(ChatRole.Assistant, fullContent);
                        if (reasoningText.Length > 0 || reasoningProtectedData.Count > 0)
                        {
                            // Preserved (not just streamed) so a provider that requires
                            // its signed reasoning block back on the next turn — e.g.
                            // Claude extended thinking followed by tool use — keeps
                            // working once this message round-trips through
                            // IChatMessageStore and back into `messages` above.
                            assistantMessage.Contents.Add(new TextReasoningContent(reasoningText)
                            {
                                ProtectedData = reasoningProtectedData.Count > 0 ? string.Concat(reasoningProtectedData) : null
                            });
                        }
                        foreach (var tc in toolCalls) assistantMessage.Contents.Add(tc);
                        messages.Add(assistantMessage);

                        // Save Assistant Message
                        if (sessionId.HasValue && _messageStore != null)
                        {
                            await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Assistant, DateTimeOffset.UtcNow)
                            {
                                TenantId = tenantId,
                                Content = string.IsNullOrEmpty(fullContent) ? null : fullContent,
                                AIContents = assistantMessage.Contents.ToList(),
                                RunId = runId.Value
                            }, CancellationToken.None);
                        }
                    }

                    // Resolve provider/model metadata once so per-model usage
                    // attribution is available even without a pricing service.
                    var providerName = modelMetadata?.ProviderName ?? "unknown";
                    var modelId = responseModelId
                        ?? (string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId)
                        ?? modelMetadata?.DefaultModelId
                        ?? "unknown";

                    if (usage is not null)
                    {
                        // Convert safely handling potential nulls and types
                        var inputTokens = (int)(usage.InputTokenCount ?? 0);
                        var outputTokens = (int)(usage.OutputTokenCount ?? 0);
                        var cacheReadTokens = (int?)(usage.CachedInputTokenCount) ?? 0;
                        // Cache writes have no UsageDetails field; providers report them as an additional count.
                        int? cacheWriteTokens = usage.AdditionalCounts is { } additionalCounts
                            && additionalCounts.TryGetValue("cache_write_input_tokens", out var cacheWriteCount)
                                ? (int)cacheWriteCount
                                : null;
                        var reasoningTokens = (int?)(usage.ReasoningTokenCount) ?? 0;

                        // Fetch pricing if service available
                        ModelPricing? pricing = null;
                        decimal? estimatedCost = null;

                        if (_pricingService != null)
                        {
                            // The price of the tier the provider served the call in (a Bedrock priority call is billed at the priority
                            // price); a tier without a price leaves the call unpriced, never at the standard rate.
                            pricing = (await _pricingService.GetPricingAsync(providerName, modelId, CancellationToken.None))
                                ?.ForServiceTier(resolvedServiceTier);
                        }

                        int? cacheWrite1hTokens = usage.AdditionalCounts is { } oneHourCounts
                            && oneHourCounts.TryGetValue("cache_write_1h_input_tokens", out var oneHourCount)
                                ? (int)oneHourCount
                                : null;
                        var usageDetails = new TokenUsage(inputTokens, outputTokens, cacheReadTokens, CacheWriteTokens: cacheWriteTokens, ReasoningTokens: reasoningTokens, CacheWrite1hTokens: cacheWrite1hTokens);
                        if (pricing != null)
                        {
                            estimatedCost = _costCalculator.Calculate(usageDetails, pricing);
                        }

                        var isPartialUsage = usagePartial || streamFailure is not null;
                        var isUnpriced = _pricingService is not null && pricing is null;
                        modelCall.RecordUsage(providerName, modelId, usage, estimatedCost, pricing?.Currency, isUnpriced, isPartialUsage);
                        modelCall.Complete();
                        if (isUnpriced && UnpricedModelsWarned.TryAdd($"{providerName}|{modelId}", 0))
                        {
                            _logger?.LogWarning(
                                "Model {Model} has no price; its calls are recorded as unpriced. Add Modules:{Provider}:Pricing:{Model}.",
                                modelId, providerName, modelId);
                        }

                        var usageMessage = $"Input: {inputTokens} | Output: {outputTokens}";
                        if (cacheReadTokens > 0)
                        {
                            usageMessage += $" | Cache read: {cacheReadTokens}";
                        }

                        if (cacheWriteTokens > 0)
                        {
                            usageMessage += $" | Cache write: {cacheWriteTokens}";
                        }

                        if (Lari.AI.Runtime.Observability.Application.ModelCallTelemetry.CacheHitRatio(providerName, inputTokens, cacheReadTokens, cacheWriteTokens) is { } cacheHitRatio)
                        {
                            usageMessage += $" | Cache hit: {cacheHitRatio:P0}";
                        }

                        if (reasoningTokens > 0)
                        {
                            usageMessage += $" | Thinking: {reasoningTokens}";
                        }

                        if (estimatedCost.HasValue)
                        {
                            usageMessage += $" | Est. Cost: {estimatedCost:F6} {pricing?.Currency ?? "USD"}";
                        }

                        if (isUnpriced)
                        {
                            usageMessage += " | Cost: unpriced";
                        }

                        if (isPartialUsage)
                        {
                            // The call did not finish: these counts are the last the provider reported, a lower bound.
                            usageMessage += " | Partial (lower bound)";
                        }

                        var usageEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.UsageRecorded, usageMessage, tenantId) with
                        {
                            Data = new LariUsageRecorded(usageDetails, estimatedCost, pricing?.Currency ?? "USD")
                        };
                        // The provider already charged for this call, so the accounting below does not honour the run's
                        // cancellation: a caller that cancels right after the last chunk is still billed.
                        // Cost-tracking design: with many agents/runs
                        // committing usage against the SAME session in parallel, an
                        // atomic $inc on the session document still serializes
                        // every commit through MongoDB's per-document lock — the
                        // ledger insert below has no shared document to contend on,
                        // so it scales independently of how many agents write
                        // concurrently. It is always written, synchronously, as the
                        // durable source of truth for billing/analytics — never
                        // silently lost. It is written before the usage event is
                        // published, so a failing event bus cannot lose the row.
                        if (_ledgerWriter is not null && !string.IsNullOrEmpty(tenantId))
                        {
                            if (await _ledgerWriter.WriteWithOutcomeAsync(
                                new EmbeddingUsageRecord(
                                    Id: Guid.NewGuid(),
                                    TenantId: tenantId,
                                    Purpose: EmbeddingUsagePurpose.ChatCompletion,
                                    Tokens: usageDetails.TotalTokens,
                                    UserId: request.UserId,
                                    SessionId: sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(),
                                    RunId: runId.Value.ToString(),
                                    AgentId: agent.Id.Value.ToString(), AgentName: agent.Name,
                                    ModuleName: providerName,
                                    Model: modelId,
                                    Cost: estimatedCost,
                                    Currency: pricing?.Currency ?? "USD",
                                    Timestamp: DateTimeOffset.UtcNow,
                                    InputTokens: usageDetails.InputTokens,
                                    OutputTokens: usageDetails.OutputTokens,
                                    CacheReadTokens: usageDetails.CacheReadTokens,
                                    CacheWriteTokens: usageDetails.CacheWriteTokens,
                                    IsPartial: isPartialUsage,
                                    ReasoningTokens: usageDetails.ReasoningTokens,
                                    CacheWrite1hTokens: usageDetails.CacheWrite1hTokens,
                                    Executor: agent.ExecutionKind,
                                    RootRunId: request.RootRunId?.Value.ToString(),
                                    ServiceTier: resolvedServiceTier),
                                CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                            {
                                budgetReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                            }
                        }

                        usageEvent = await PublishEventAsync(usageEvent, context, CancellationToken.None);
                        yield return usageEvent;

                        // The ChatSession's TotalUsage/TotalCost/ModelUsage are now a
                        // best-effort *cache* for fast reads (budget projection below,
                        // UI display), not the source of truth (the ledger write
                        // above is). The budget decision is made from a snapshot of
                        // that cache plus this call's own delta computed in memory —
                        // it does not read-your-writes across concurrent agents on
                        // the same session (two agents can both see the same
                        // slightly-stale cache and both proceed), which is the
                        // accepted trade-off for removing the shared-document
                        // bottleneck: a brief, small budget overshoot under heavy
                        // parallelism instead of every commit queueing on one lock.
                        if (sessionId.HasValue && _sessionStore != null)
                        {
                            var cachedSession = await _sessionStore.GetAsync(sessionId.Value, tenantId, CancellationToken.None);
                            if (cachedSession != null)
                            {
                                var projectedTokens = cachedSession.TotalUsage.TotalProcessedTokens
                                    + cachedSession.EmbeddingTokens
                                    + usageDetails.TotalProcessedTokens;

                                LariException? budgetBreach = null;
                                if (_budgetService != null)
                                {
                                    try
                                    {
                                        await _budgetService.ValidateConversationUsageAsync(
                                            tenantId,
                                            request.UserId,
                                            agent.Id.Value.ToString(),
                                            projectedTokens,
                                            CancellationToken.None);
                                    }
                                    catch (LariException ex) when (ex.Category == LariErrorCategory.BudgetExceeded)
                                    {
                                        budgetBreach = ex;
                                    }
                                }

                                if (budgetBreach is not null)
                                {
                                    // The cache is never touched for a breaching call —
                                    // there is nothing to compensate/reverse, unlike the
                                    // previous "increment then reverse on breach" design.
                                    var exceededEvent = await FinishAsync(
                                        runId,
                                        tenantId,
                                        AgentRunState.Failed,
                                        AgentRunEventType.BudgetExceeded,
                                        budgetBreach.Message,
                                        budgetBreach.Message);
                                    if (exceededEvent is not null)
                                    {
                                        yield return exceededEvent;
                                    }

                                    yield break;
                                }

                                // Fire-and-forget: the cache converges eventually; the
                                // caller (and the run loop) never waits on it.
                                _ = UpdateSessionUsageCacheAsync(
                                    sessionId.Value, tenantId, providerName, modelId, usageDetails, estimatedCost ?? 0m, pricing?.Currency, isUnpriced);
                            }
                        }
                        else if (_sessionStore is not null && ParentSessionOf(request) is { } parentSession)
                        {
                            // A delegated child has no session of its own: its usage is part of the parent's session, so the
                            // session screens show everything the conversation caused. The per-conversation cap is only checked
                            // for the session the request itself runs in.
                            _ = UpdateSessionUsageCacheAsync(
                                parentSession, tenantId, providerName, modelId, usageDetails, estimatedCost ?? 0m, pricing?.Currency, isUnpriced);
                        }
                    }
                    else if (_ledgerWriter is not null
                        && !string.IsNullOrEmpty(tenantId)
                        && (streamFailure is null || fullContent.Length > 0 || toolCalls.Count > 0))
                    {
                        // The call was made and the provider reported no usage (or the stream broke before it did): the row is kept
                        // so the call is visible, with no tokens and no cost, flagged as unavailable. A failure before anything
                        // arrived is a refused request and writes nothing.
                        if (await _ledgerWriter.WriteWithOutcomeAsync(
                            new EmbeddingUsageRecord(
                                Id: Guid.NewGuid(),
                                TenantId: tenantId,
                                Purpose: EmbeddingUsagePurpose.ChatCompletion,
                                Tokens: 0,
                                UserId: request.UserId,
                                SessionId: sessionId?.ToString() ?? ParentSessionOf(request)?.ToString(),
                                RunId: runId.Value.ToString(),
                                AgentId: agent.Id.Value.ToString(), AgentName: agent.Name,
                                ModuleName: providerName,
                                Model: modelId,
                                Cost: null,
                                Currency: "USD",
                                Timestamp: DateTimeOffset.UtcNow,
                                UsageUnavailable: true,
                                IsPartial: streamFailure is not null || cancellationToken.IsCancellationRequested,
                                Executor: agent.ExecutionKind,
                                RootRunId: request.RootRunId?.Value.ToString()),
                            CancellationToken.None) != UsageLedgerWriteOutcome.Stored)
                        {
                            budgetReleaseMode = BudgetReleaseMode.KeepUntilExpiry;
                        }
                    }

                    modelCall.Complete();
                    streamFailure?.Throw();
                }
                finally
                {
                    if (budgetHold is not null)
                    {
                        await _budgetService!.ReleaseReservationAsync(budgetHold, budgetReleaseMode, CancellationToken.None);
                    }
                }
            }
            else
            {
                // Prefer the durable round checkpoint. Falling back to the
                // last assistant message keeps pre-checkpoint runs resumable.
                if (resumeCheckpoint is { Calls.Count: > 0 })
                {
                    toolCalls.AddRange(resumeCheckpoint.Calls.Select(ToFunctionCallContent));
                }
                else
                {
                    var lastMsg = messages.LastOrDefault();
                    if (lastMsg is not null && lastMsg.Role == ChatRole.Assistant)
                    {
                        toolCalls.AddRange(lastMsg.Contents.OfType<FunctionCallContent>());
                    }
                }
                skipModelCall = false; // Next iteration will call the model normally
                resumePendingToolCalls = false;
            }

            if (toolCalls.Count == 0
                && !cancellationToken.IsCancellationRequested
                && string.IsNullOrWhiteSpace(fullContent))
            {
                const string message = "The model returned no response or tool calls. No requested work was completed; check the model and provider configuration, or retry.";
                var failedEvent = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    message,
                    "Model returned neither assistant text nor tool calls.",
                    data: new { reason = "empty_model_response" });
                if (failedEvent is not null)
                {
                    yield return failedEvent;
                }

                yield break;
            }

            if (toolCalls.Count == 0
                && responseSchemaNode is not null
                && !cancellationToken.IsCancellationRequested
                && JsonSchemaSubset.Validate(responseSchemaNode, fullContent) is { } violation)
            {
                // The final answer is the model's last message and it has already been streamed and stored, so the raw
                // text stays available in the transcript. The run ends here and the model is not asked again: a retry
                // would hide the failure and spend a second call. The event carries the violation (a path, never the
                // value). The raw text goes to the log only, which the logging pipeline redacts.
                _logger?.LogWarning(
                    "Run {RunId} of agent {AgentName} ended: the final answer does not follow the response schema ({Violation}). RawOutput={RawOutput}",
                    runId.Value,
                    agent.Name,
                    violation,
                    fullContent.Length > 4000 ? fullContent[..4000] + "..." : fullContent);
                var schemaFailed = await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    $"The final answer of agent '{agent.Name}' does not follow its response schema. {violation}",
                    StructuredOutputErrors.InvalidCode,
                    data: new
                    {
                        reason = StructuredOutputErrors.InvalidCode,
                        code = StructuredOutputErrors.InvalidCode,
                        violation,
                        outputCharacters = fullContent.Length
                    });
                if (schemaFailed is not null)
                {
                    yield return schemaFailed;
                }

                yield break;
            }

            if (toolCalls.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                DebugLog(
                    "Execution loop stopping after model response. RunId={RunId} Agent={AgentName} Iteration={Iteration} Reason={Reason} Cancelled={Cancelled} OutputCharacters={OutputCharacters}",
                    runId.Value,
                    agent.Name,
                    loopCount + 1,
                    toolCalls.Count == 0 ? "no-tool-calls" : "cancellation-requested",
                    cancellationToken.IsCancellationRequested,
                    fullContent.Length);
                if (toolCalls.Count == 0)
                {
                    finalOutput = fullContent;
                }

                break;
            }

            // Execute tool calls
            DebugLog(
                "Tool round starting. RunId={RunId} Agent={AgentName} Iteration={Iteration} ToolCallCount={ToolCallCount} ToolCalls={ToolCalls}",
                runId.Value,
                agent.Name,
                loopCount + 1,
                toolCalls.Count,
                string.Join(",", toolCalls.Select(toolCall => $"{toolCall.Name}:{toolCall.CallId}")));
            var toolRequestedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallRequested,
                $"Model requested {toolCalls.Count} tool calls.", tenantId);
            toolRequestedEvent = await PublishEventAsync(toolRequestedEvent, context, cancellationToken);
            yield return toolRequestedEvent;

            var toolResultMessage = new ChatMessage(ChatRole.Tool, "");
            var completedToolResults = isResumingCheckpointedRound
                ? resumeCheckpoint!.CompletedCalls.ToList()
                : [];
            if (isResumingCheckpointedRound && resumeCheckpoint is { ToolCallCount: null })
            {
                // A checkpoint written before the run-wide counters were persisted: the
                // completed calls of the round are the only record of what ran.
                totalToolCalls = completedToolResults.Count(result =>
                    !delegateFunctionsByName.ContainsKey(result.ToolName));
                totalDelegations = completedToolResults.Count(result =>
                    delegateFunctionsByName.ContainsKey(result.ToolName));
            }
            var completedById = completedToolResults
                .ToDictionary(result => result.CallId, StringComparer.Ordinal);
            var checkpointCalls = toolCalls
                .Select(call => new ToolCallCheckpointEntry(
                    call.CallId,
                    call.Name,
                    JsonSerializer.Serialize(call.Arguments)))
                .ToArray();

            // The durable state of this round. It carries the run-wide counters, so a pause and its
            // resume agree on how much of MaxIterations, MaxToolCalls and MaxChildAgents was used.
            ToolCallCheckpoint BuildCheckpoint(
                string? waitingForApprovalCallId = null,
                ToolCallDelegationWait? waitingForDelegation = null,
                string? transcriptJson = null)
                => new(
                    checkpointCalls,
                    completedToolResults.ToArray(),
                    WaitingForApprovalCallId: waitingForApprovalCallId,
                    CreatedAt: resumeCheckpoint?.CreatedAt ?? DateTimeOffset.UtcNow,
                    ToolCallCount: totalToolCalls,
                    DelegationCount: totalDelegations,
                    IterationCount: loopCount,
                    WaitingForDelegation: waitingForDelegation,
                    TranscriptJson: transcriptJson);

            if (!isResumingCheckpointedRound || resumeCheckpoint is null)
            {
                await _runStore.SetToolCallCheckpointAsync(runId, BuildCheckpoint(), cancellationToken);
            }

            async ValueTask RecordCheckpointResultAsync(
                string callId,
                string toolName,
                string response,
                bool isError,
                bool rejected = false)
            {
                if (completedById.ContainsKey(callId))
                {
                    return;
                }

                var checkpointResult = new ToolCallCheckpointResult(
                    callId,
                    toolName,
                    response,
                    isError,
                    rejected);
                completedToolResults.Add(checkpointResult);
                completedById[callId] = checkpointResult;
                await _runStore.SetToolCallCheckpointAsync(runId, BuildCheckpoint(), cancellationToken);
            }

            foreach (var toolCall in toolCalls)
            {
                if (completedById.TryGetValue(toolCall.CallId, out var completedCheckpoint))
                {
                    // This call was completed before an approval pause. Do
                    // not invoke it or emit a second completion event on resume.
                    toolResultMessage.Contents.Add(
                        new FunctionResultContent(toolCall.CallId, completedCheckpoint.Response));
                    continue;
                }

                if (delegateFunctionsByName.TryGetValue(toolCall.Name, out var delegateFunction))
                {
                    DebugLog(
                        "Delegation tool call received. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} TargetAgentId={TargetAgentId} DelegationDepth={DelegationDepth} TaskCharacters={TaskCharacters}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        delegateFunction.TargetAgentId.Value,
                        context.Request.DelegationDepth,
                        GetStringArgumentLength(toolCall.Arguments, "task"));

                    var targetAgent = await _agentRegistry.GetAsync(
                        delegateFunction.TargetAgentId,
                        tenantId,
                        null,
                        cancellationToken);
                    var delegationContext = new ToolInvocationContext(
                        toolCall.CallId,
                        toolCall.Name,
                        JsonSerializer.Serialize(toolCall.Arguments),
                        runId,
                        tenantId)
                    {
                        UserId = userId,
                        SessionId = sessionId?.ToString() ?? string.Empty,
                        ParentChatClientName = agent.ChatClientName,
                        ParentModelId = agent.ModelId
                    };
                    if (targetAgent is null
                        || !await _toolExposurePolicy.CanRunAgentAsync(
                            targetAgent,
                            delegationContext,
                            cancellationToken))
                    {
                        var targetName = targetAgent?.Name ?? delegateFunction.TargetAgentId.Value.ToString();
                        var deniedMessage = targetAgent is null
                            ? $"Delegation denied: target agent '{targetName}' is no longer available."
                            : $"Authorization denied: the requesting user is not permitted to execute delegated agent '{targetName}'.";
                        DebugLog(
                            "Delegation denied. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} TargetAgentId={TargetAgentId} TargetFound={TargetFound}",
                            runId.Value,
                            agent.Name,
                            toolCall.Name,
                            toolCall.CallId,
                            delegateFunction.TargetAgentId.Value,
                            targetAgent is not null);
                        var deniedEvent = CreateEvent(
                            runId,
                            await seq.NextAsync(),
                            AgentRunEventType.ToolAuthorizationDenied,
                            deniedMessage,
                            tenantId)
                            with
                        {
                            Data = new
                            {
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                arguments = toolCall.Arguments,
                                targetAgentId = delegateFunction.TargetAgentId.Value,
                                targetAgentName = targetAgent?.Name,
                                isError = true
                            }
                        };
                        deniedEvent = await PublishEventAsync(deniedEvent, context, cancellationToken);
                        yield return deniedEvent;
                        toolResultMessage.Contents.Add(new FunctionResultContent(
                            toolCall.CallId,
                            deniedMessage));
                        await RecordCheckpointResultAsync(
                            toolCall.CallId,
                            toolCall.Name,
                            deniedMessage,
                            isError: true);
                        continue;
                    }

                    if (totalDelegations >= _runtimeLimits.MaxChildAgents)
                    {
                        DebugLog(
                            "Delegation rejected by child-agent limit. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} CurrentDelegations={CurrentDelegations} MaxChildAgents={MaxChildAgents}",
                            runId.Value,
                            agent.Name,
                            toolCall.Name,
                            toolCall.CallId,
                            totalDelegations,
                            _runtimeLimits.MaxChildAgents);
                        var childLimitEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                            $"Delegation to agent '{delegateFunction.TargetAgentId.Value}' rejected: max child agents ({_runtimeLimits.MaxChildAgents}) reached.",
                            tenantId)
                            with
                        {
                            Data = new
                            {
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                targetAgentId = delegateFunction.TargetAgentId.Value,
                                targetAgentName = targetAgent?.Name,
                                isError = true
                            }
                        };
                        childLimitEvent = await PublishEventAsync(childLimitEvent, context, cancellationToken);
                        yield return childLimitEvent;

                        toolResultMessage.Contents.Add(new FunctionResultContent(
                            toolCall.CallId,
                            $"Delegation rejected: max child agents ({_runtimeLimits.MaxChildAgents}) reached."));
                        await RecordCheckpointResultAsync(
                            toolCall.CallId,
                            toolCall.Name,
                            $"Delegation rejected: max child agents ({_runtimeLimits.MaxChildAgents}) reached.",
                            isError: true);
                        continue;
                    }

                    totalDelegations++;

                    var task = toolCall.Arguments is not null
                        && toolCall.Arguments.TryGetValue("task", out var taskArgument)
                        && taskArgument is not null
                        ? taskArgument.ToString() ?? string.Empty
                        : string.Empty;

                    var delegationEvents = Channel.CreateBounded<AgentRunEvent>(
                        new BoundedChannelOptions(256)
                        {
                            SingleReader = true,
                            SingleWriter = true,
                            FullMode = BoundedChannelFullMode.Wait
                        });
                    var delegationTask = ExecuteDelegationAsync(
                        context,
                        seq,
                        runId,
                        tenantId,
                        userId,
                        delegateFunction.TargetAgentId,
                        targetAgent?.Name ?? delegateFunction.TargetAgentId.Value.ToString(),
                        toolCall.CallId,
                        task,
                        delegationEvents.Writer,
                        cancellationToken);

                    await foreach (var delegationEvent in delegationEvents.Reader.ReadAllAsync(cancellationToken))
                    {
                        yield return delegationEvent;
                    }

                    var outcome = await delegationTask;

                    DebugLog(
                        "Delegation finished. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} TargetAgent={TargetAgentName} ChildRunId={ChildRunId} Status={Status} AnswerCharacters={AnswerCharacters}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        targetAgent?.Name ?? delegateFunction.TargetAgentId.Value.ToString(),
                        outcome.ChildRunId.Value,
                        outcome.Status,
                        outcome.Answer.Length);

                    if (outcome.IsPending)
                    {
                        // the child waits for approval, so this run has no answer yet. It pauses on the
                        // delegated run and resumes with the child's result once that run has finished.
                        string? delegationTranscriptJson = null;
                        if (!durableHistory)
                        {
                            var capture = await CapturePausedTranscriptAsync(messages, runId, tenantId);
                            if (capture.Failure is not null || capture.Json is null)
                            {
                                if (capture.Failure is not null)
                                {
                                    yield return capture.Failure;
                                }

                                yield break;
                            }

                            delegationTranscriptJson = capture.Json;
                        }

                        await _runStore.SetToolCallCheckpointAsync(
                            runId,
                            BuildCheckpoint(
                                waitingForDelegation: new ToolCallDelegationWait(toolCall.CallId, outcome.ChildRunId),
                                transcriptJson: delegationTranscriptJson),
                            cancellationToken);

                        // Same order as an approval pause: the state is visible before the child can hand its result over.
                        await _runStore.UpdateStateAsync(runId, AgentRunState.WaitingForApproval, cancellationToken);

                        // The child may have finished after it paused and before this run recorded its pause (on this
                        // node or another). Its terminal state is stored, so look for it now: when the child is
                        // terminal, claim this run back and continue with its result. When the claim is lost, the
                        // child's side claimed first and continues this run; nothing more to do here.
                        var childRun = await _runStore.GetAsync(outcome.ChildRunId, tenantId, CancellationToken.None);
                        if (childRun is null || !AgentRunTransitions.IsTerminal(childRun.State))
                        {
                            yield break; // End the stream here. The delegated child's completion resumes this run.
                        }

                        var claimedBack = true;
                        try
                        {
                            await _runStore.UpdateStateAsync(
                                runId,
                                AgentRunState.Running,
                                CancellationToken.None,
                                expectedFrom: AgentRunState.WaitingForApproval);
                        }
                        catch (InvalidOperationException)
                        {
                            claimedBack = false;
                        }

                        if (!claimedBack)
                        {
                            yield break;
                        }

                        var childAnswer = await ReadRunAnswerAsync(outcome.ChildRunId);
                        outcome = new DelegationOutcome(
                            delegateFunction.TargetAgentId,
                            outcome.ChildRunId,
                            childRun.State,
                            DescribeDelegationResult(childRun.State, childAnswer));
                    }

                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, outcome.Answer));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        outcome.Answer,
                        outcome.Status is not AgentRunState.Completed);
                    continue;
                }

                if (totalToolCalls >= _runtimeLimits.MaxToolCalls)
                {
                    var limitEvent = await FinishAsync(
                        runId,
                        tenantId,
                        AgentRunState.Failed,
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

                var argumentsJson = JsonSerializer.Serialize(toolCall.Arguments);
                DebugLog(
                    "Regular tool call received. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} ArgumentKeys={ArgumentKeys} TotalToolCalls={TotalToolCalls}",
                    runId.Value,
                    agent.Name,
                    toolCall.Name,
                    toolCall.CallId,
                    string.Join(",", toolCall.Arguments?.Keys ?? []),
                    totalToolCalls);
                var invocationContext = new ToolInvocationContext(
                    toolCall.CallId,
                    toolCall.Name,
                    argumentsJson,
                    runId,
                    tenantId)
                {
                    UserId = userId,
                    SessionId = sessionId?.ToString() ?? string.Empty,
                    WorkspaceSessionId = request.WorkspaceSessionId,
                    RootRunId = request.RootRunId,
                    ParentChatClientName = agent.ChatClientName,
                    ParentModelId = agent.ModelId
                };
                // Resolve, validate, authorize and approve in the shared pipeline. A decision already taken for this
                // call (the run is resuming after an approval) is handed to it; everything it refuses is reported here.
                ToolCallApproval? approvalDecision = null;
                if (isResumingCheckpointedRound
                    && resumeCheckpoint is { ApprovalGranted: { } granted }
                    && string.Equals(
                        resumeCheckpoint.WaitingForApprovalCallId,
                        toolCall.CallId,
                        StringComparison.Ordinal))
                {
                    approvalDecision = new ToolCallApproval(
                        granted,
                        resumeCheckpoint.ApprovalReason,
                        resumeCheckpoint.ApprovalDecidedBy);

                    // The decision was published as ApprovalDecided by the approval route; the replica that resumes the
                    // run hands it to the hooks of this event type (once: the checkpoint is consumed by this resume).
                    await RunHooksOnlyAsync(
                        CreateEvent(
                            runId,
                            0,
                            AgentRunEventType.ApprovalDecided,
                            $"Tool call {toolCall.CallId} {(granted ? "approved" : "rejected")}.",
                            tenantId) with
                        {
                            Data = new
                            {
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                decision = granted ? "approved" : "rejected",
                                decidedBy = resumeCheckpoint.ApprovalDecidedBy,
                                reason = granted ? null : resumeCheckpoint.ApprovalReason
                            }
                        },
                        context,
                        cancellationToken);
                }

                var prepared = await _toolPipeline.PrepareAsync(
                    new ToolCallRequest(invocationContext, ToolCallOrigin.ModelLoop)
                    {
                        Agent = agent,
                        VisibleToolNames = functions.Select(function => function.Name).ToArray(),
                        Approval = approvalDecision,
                        MaxInlineCharacters = contextBudget.MaxToolResponseCharacters
                    },
                    cancellationToken);
                var toolDescriptor = prepared.Descriptor;

                if (prepared.Status is ToolCallStatus.NotVisible)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeNotVisible);
                    var hiddenToolEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ToolAuthorizationDenied,
                        prepared.Message!,
                        tenantId) with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            reason = prepared.Reason,
                            isError = true
                        }
                    };
                    hiddenToolEvent = await PublishEventAsync(hiddenToolEvent, context, cancellationToken);
                    yield return hiddenToolEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true);
                    continue;
                }

                if (prepared.Status is ToolCallStatus.InvalidArguments)
                {
                    // The call never runs, but it is a tool call: it is counted and gets an Error span that carries the
                    // fixed error code only, never the arguments or the validation message.
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeInvalidArguments);
                    using (var invalidActivity = LariDiagnostics.StartToolCall(toolCall.Name, toolCall.CallId))
                    {
                        LariDiagnostics.FailToolCall(invalidActivity, ToolErrorCodes.InvalidArguments);
                    }

                    DebugLog(
                        "Tool call rejected by schema validation. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Problem={Problem}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        prepared.Reason);
                    var validationFailedEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) failed schema validation: {prepared.Reason}.",
                        tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            isError = true,
                            errorCode = ToolErrorCodes.InvalidArguments,
                            retryable = false
                        }
                    };
                    validationFailedEvent = await PublishEventAsync(validationFailedEvent, context, cancellationToken);
                    yield return validationFailedEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true);
                    continue;
                }

                if (prepared.Status is ToolCallStatus.Denied)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeDenied);
                    DebugLog(
                        "Tool call denied by authorization. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Reason={Reason}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        prepared.Reason);
                    var deniedEvent = CreateEvent(
                        runId,
                        await seq.NextAsync(),
                        AgentRunEventType.ToolAuthorizationDenied,
                        prepared.Reason ?? $"Access denied for tool '{toolCall.Name}'.",
                        tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            reason = prepared.Reason
                        }
                    };
                    deniedEvent = await PublishEventAsync(deniedEvent, context, cancellationToken);
                    yield return deniedEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true);
                    continue;
                }

                // A background tool never pauses the run and never runs inside it: the call is recorded as a durable action
                // (waiting for approval when the tool needs it) and the model gets the action id back at once. A decision already
                // taken inline for this call (a run that paused before the tool was switched to background) is honoured as before.
                if (toolDescriptor is { ExecutionMode: ToolExecutionMode.Background }
                    && approvalDecision is null
                    && prepared.Status is ToolCallStatus.ApprovalRequired or ToolCallStatus.Ready)
                {
                    totalToolCalls++;
                    string backgroundReply;
                    var backgroundIsError = false;
                    Lari.AI.Core.BackgroundActions.Domain.BackgroundAction? backgroundAction = null;
                    var backgroundCreated = false;
                    if (_backgroundActions is null)
                    {
                        backgroundReply = $"Tool '{toolCall.Name}' runs in the background, which this host does not support; it was not run.";
                        backgroundIsError = true;
                    }
                    else
                    {
                        try
                        {
                            (backgroundAction, backgroundCreated) = await _backgroundActions.RequestAsync(
                                new Lari.AI.Runtime.BackgroundActions.BackgroundActionRequest(
                                    tenantId,
                                    userId,
                                    agent.Id.Value,
                                    agent.Name,
                                    runId.Value,
                                    context.Request.RootRunId?.Value,
                                    sessionId?.ToString(),
                                    // The id comes from the model: a control character (U+0000) in it would be rejected by a
                                    // PostgreSQL text column, so it is cleaned the same way every time the call is replayed.
                                    SensitiveText.StripControlCharacters(toolCall.CallId) ?? string.Empty,
                                    toolCall.Name,
                                    argumentsJson,
                                    toolDescriptor,
                                    SensitiveText.StripControlCharacters(toolDescriptor.Annotation)),
                                cancellationToken);
                            backgroundReply = _backgroundActions.BuildModelReply(backgroundAction);
                        }
                        catch (Lari.AI.Runtime.BackgroundActions.BackgroundActionRefusedException refused)
                        {
                            backgroundReply = refused.Message;
                            backgroundIsError = true;
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            // A store outage must not fail the whole run: the model gets a tool error and can carry on. The log
                            // carries the exception type and message only, never the arguments.
                            _logger?.LogWarning(
                                "Background action for tool {ToolName} in run {RunId} could not be recorded: {ErrorType}: {ErrorMessage}",
                                toolCall.Name, runId.Value, exception.GetType().Name, SensitiveText.RedactSecrets(exception.Message));
                            backgroundReply = $"Tool '{toolCall.Name}' could not be queued in the background right now; it was not run. Try again later.";
                            backgroundIsError = true;
                        }
                    }

                    if (backgroundAction is not null && backgroundCreated)
                    {
                        var requestedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.BackgroundActionRequested,
                            $"Tool '{toolCall.Name}' ({toolCall.CallId}) was requested as background action {backgroundAction.Id}.", tenantId)
                            with
                        {
                            Data = new
                            {
                                actionId = backgroundAction.Id,
                                toolCallId = toolCall.CallId,
                                toolName = toolCall.Name,
                                status = backgroundAction.Status.ToString(),
                                argumentsSummary = backgroundAction.ArgumentsSummary,
                                risk = toolDescriptor.Risk.ToString(),
                                requiresApproval = backgroundAction.RequiresApproval,
                                annotation = toolDescriptor.Annotation,
                                annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments)
                            }
                        };
                        requestedEvent = await PublishEventAsync(requestedEvent, context, cancellationToken);
                        yield return requestedEvent;
                    }

                    var backgroundCompletedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        backgroundIsError
                            ? $"Tool '{toolCall.Name}' ({toolCall.CallId}) could not be started in the background."
                            : $"Tool '{toolCall.Name}' ({toolCall.CallId}) was recorded as a background action.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments),
                            result = backgroundReply,
                            isError = backgroundIsError,
                            backgroundActionId = backgroundAction?.Id,
                            backgroundStatus = backgroundAction?.Status.ToString()
                        }
                    };
                    backgroundCompletedEvent = await PublishEventAsync(backgroundCompletedEvent, context, cancellationToken);
                    yield return backgroundCompletedEvent;
                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, backgroundReply));
                    await RecordCheckpointResultAsync(toolCall.CallId, toolCall.Name, backgroundReply, backgroundIsError);
                    continue;
                }

                ToolInvocationResult? result = null;
                Exception? error = null;

                // The approver of this call, if a human approved it. Reported on ToolCallStarted.
                string? approvedBy = null;

                if (prepared.Status is ToolCallStatus.ApprovalRequired)
                {
                    DebugLog(
                        "Tool call is waiting for approval. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Risk={Risk} RequiresApproval={RequiresApproval}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        toolDescriptor!.Risk,
                        toolDescriptor.RequiresApproval);
                    // A run without durable history continues from this transcript after the
                    // decision. It is stored in the checkpoint, because the loop below does not survive the pause.
                    string? approvalTranscriptJson = null;
                    if (!durableHistory)
                    {
                        var capture = await CapturePausedTranscriptAsync(messages, runId, tenantId);
                        if (capture.Failure is not null || capture.Json is null)
                        {
                            if (capture.Failure is not null)
                            {
                                yield return capture.Failure;
                            }

                            yield break;
                        }

                        approvalTranscriptJson = capture.Json;
                    }

                    await _runStore.SetToolCallCheckpointAsync(
                        runId,
                        BuildCheckpoint(waitingForApprovalCallId: toolCall.CallId, transcriptJson: approvalTranscriptJson),
                        cancellationToken);

                    // Make the run state visible before publishing the
                    // event. The UI can render the approval button and a
                    // user can click it immediately; TryDecideToolCallAsync
                    // must already see WaitingForApproval or that first
                    // click would race into a false conflict.
                    await _runStore.UpdateStateAsync(runId, AgentRunState.WaitingForApproval, cancellationToken);

                    var approvalEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ApprovalRequested,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) requires manual approval.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            risk = toolDescriptor.Risk.ToString(),
                            requiresApproval = true,
                            description = toolDescriptor.Description,
                            annotation = toolDescriptor.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor.Annotation, toolCall.Arguments)
                        }
                    };
                    LariDiagnostics.RecordApprovalRequested();
                    approvalEvent = await PublishEventAsync(approvalEvent, context, cancellationToken);
                    yield return approvalEvent;

                    yield break; // End the stream here. Resuming will pick up.
                }

                if (prepared.Status is ToolCallStatus.ApprovalRejected)
                {
                    LariDiagnostics.RecordToolInvocation(toolCall.Name, LariDiagnostics.ToolOutcomeRejected);
                    DebugLog(
                        "Tool call rejected by approval decision. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Reason={Reason}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        prepared.Reason);
                    // A reviewer explicitly rejected this call, so unlike the "no decision yet" case above
                    // it must not ask for approval again. The rejection (and its reason, if any) is the
                    // tool result, so the model can adapt instead of repeating the same call.
                    var rejectedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        prepared.Message!, tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            arguments = toolCall.Arguments,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            isError = true,
                            rejected = true,
                            reason = prepared.Reason,
                            decidedBy = prepared.DecidedBy,
                            errorCode = ToolErrorCodes.ApprovalRejected,
                            retryable = false
                        }
                    };
                    rejectedEvent = await PublishEventAsync(rejectedEvent, context, cancellationToken);
                    yield return rejectedEvent;
                    toolResultMessage.Contents.Add(
                        new FunctionResultContent(toolCall.CallId, prepared.Message));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        prepared.Message!,
                        isError: true,
                        rejected: true);
                    continue;
                }

                approvedBy = prepared.Request.Invocation.ApprovedBy;
                invocationContext = prepared.Request.Invocation;

                // ToolCallStarted is published once the call is cleared to run: after the
                // approval gate, so a call waiting for approval has not started.
                var toolStartEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallStarted,
                    $"Starting tool '{toolCall.Name}' ({toolCall.CallId}).", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId = toolCall.CallId,
                        toolName = toolCall.Name,
                        arguments = toolCall.Arguments,
                        annotation = toolDescriptor?.Annotation,
                        annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                        approvedBy
                    }
                };
                toolStartEvent = await PublishEventAsync(toolStartEvent, context, cancellationToken);
                yield return toolStartEvent;

                using var toolActivity = LariDiagnostics.StartToolCall(toolCall.Name, toolCall.CallId);

                totalToolCalls++;
                DebugLog(
                    "Tool invocation starting. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} Timeout={Timeout}",
                    runId.Value,
                    agent.Name,
                    toolCall.Name,
                    toolCall.CallId,
                    _runtimeLimits.MaxIndividualToolDuration);

                // The pipeline bounds each individual call (default 60s) and reports a failure instead of throwing.
                var toolStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var toolCallResult = await _toolPipeline.InvokeAsync(prepared, cancellationToken);
                if (toolCallResult.Status is ToolCallStatus.Completed or ToolCallStatus.Limited)
                {
                    // A refused (limited) call is an error result the model can read, not a missing answer.
                    result = toolCallResult.Result;
                    if (toolCallResult.Status == ToolCallStatus.Limited)
                    {
                        // A call that did not run does not use up the run's tool-call budget.
                        totalToolCalls--;
                    }
                }
                else
                {
                    error = toolCallResult.Error;
                }

                LariDiagnostics.RecordToolInvocation(
                    toolCall.Name,
                    toolCallResult.Status == ToolCallStatus.Limited
                        ? LariDiagnostics.ToolOutcomeLimited
                        : error is not null || result?.IsError == true
                            ? LariDiagnostics.ToolOutcomeError
                            : LariDiagnostics.ToolOutcomeOk,
                    System.Diagnostics.Stopwatch.GetElapsedTime(toolStarted));

                if (error != null)
                {
                    LariDiagnostics.FailToolCall(toolActivity, toolCallResult.Result.ErrorCode ?? ToolErrorCodes.ToolFailed);
                    ToolFailureLog(
                        error,
                        "Tool invocation failed. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId);
                    var toolFailedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) failed: {error.Message}", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            error = error.Message,
                            isError = true,
                            errorCode = toolCallResult.Result.ErrorCode ?? ToolErrorCodes.ToolFailed,
                            retryable = toolCallResult.Result.IsRetryable
                        }
                    };
                    toolFailedEvent = await PublishEventAsync(toolFailedEvent, context, cancellationToken);
                    yield return toolFailedEvent;

                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, $"Error: {error.Message}"));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        $"Error: {error.Message}",
                        isError: true);
                }
                else if (result != null)
                {
                    DebugLog(
                        "Tool invocation returned. RunId={RunId} Agent={AgentName} Tool={ToolName} CallId={CallId} IsError={IsError} ResponseCharacters={ResponseCharacters} TotalToolCalls={TotalToolCalls}",
                        runId.Value,
                        agent.Name,
                        toolCall.Name,
                        toolCall.CallId,
                        result.IsError,
                        result.Response?.Length ?? 0,
                        totalToolCalls);

                    var toolResponse = await _placeholderSubstitution.SubstituteAsync(
                        result.Response, untrustedPlaceholderContext, cancellationToken);

                    var toolCompletedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ToolCallCompleted,
                        $"Tool '{toolCall.Name}' ({toolCall.CallId}) completed.", tenantId)
                        with
                    {
                        Data = new
                        {
                            toolCallId = toolCall.CallId,
                            toolName = toolCall.Name,
                            annotation = toolDescriptor?.Annotation,
                            annotationText = ToolAnnotationRules.Render(toolDescriptor?.Annotation, toolCall.Arguments),
                            result = toolResponse,
                            isError = result.IsError,
                            errorCode = result.ErrorCode,
                            retryable = result.IsRetryable
                        }
                    };
                    toolCompletedEvent = await PublishEventAsync(toolCompletedEvent, context, cancellationToken);
                    yield return toolCompletedEvent;

                    if (!result.IsError)
                    {
                        var skillEvent = await CreateSkillEventAsync(
                            runId,
                            seq,
                            agent,
                            tenantId,
                            toolCall.Name,
                            toolCall.Arguments,
                            toolResponse,
                            cancellationToken);
                        if (skillEvent is not null)
                        {
                            skillEvent = await PublishEventAsync(skillEvent, context, cancellationToken);
                            yield return skillEvent;
                        }
                    }

                    toolResultMessage.Contents.Add(new FunctionResultContent(toolCall.CallId, toolResponse));
                    await RecordCheckpointResultAsync(
                        toolCall.CallId,
                        toolCall.Name,
                        toolResponse,
                        result.IsError);
                }
            }

            messages.Add(toolResultMessage);

            // Save Tool Result Message
            if (sessionId.HasValue && _messageStore != null)
            {
                await _messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId.Value, ChatRole.Tool, DateTimeOffset.UtcNow)
                {
                    TenantId = tenantId,
                    AIContents = toolResultMessage.Contents.ToList(),
                    RunId = runId.Value
                }, CancellationToken.None);
            }

            // The complete tool round is now represented in the durable
            // conversation. Clearing the checkpoint prevents a later resume
            // or reconciliation pass from replaying an already committed
            // round.
            await _runStore.SetToolCallCheckpointAsync(
                runId,
                null,
                cancellationToken);

            // A read_skill call in this tool round may have activated a skill
            // (see SkillTools.ReadSkill / ISkillActivationStore) — re-resolve
            // the function list so its AllowedTools are available on the next
            // model request. Gated on SkillBindings.Count so an agent with no
            // catalog skills pays no extra registry lookups per turn.
            if (agent.SkillBindings.Count > 0)
            {
                // The prefix a provider signs reasoning against includes the tool list, so the tools already offered keep
                // their position and a skill's new tools are appended at the end.
                var toolsBeforeActivation = functions.Count;
                functions = AppendOnlyTools(functions, await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId?.ToString(), cancellationToken));
                // Any change of the tool list, an appended tool too, fails the prefix check of a thinking block signed before it, so the
                // signed payloads are cleared here instead of being refused by the API and resent (the client sends this round without thinking).
                if (functions.Count != toolsBeforeActivation) ThinkingReplay.Reset(messages);
                // A newly activated skill can add several tool schemas. Recompute the message
                // budget before the next model turn; otherwise the old first-turn budget leaves
                // the provider to account for the extra schemas without any context headroom.
                estimatedToolSchemaTokens = ContextBudgetManager.EstimateToolTokens(
                    functions,
                    contextBudget.CharactersPerToken);
                messageInputTokenBudget = Math.Max(
                    128,
                    contextBudget.InputTokenBudget - estimatedToolSchemaTokens);
                delegateFunctionsByName = functions
                    .OfType<DelegateAIFunction>()
                    .ToDictionary(function => function.Name, StringComparer.Ordinal);
                chatOptions.Tools = functions.Count > 0 ? functions.Cast<AITool>().ToList() : null;
            }

            loopCount++;

            DebugLog(
                "Tool round completed. RunId={RunId} Agent={AgentName} NextIteration={NextIteration} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                runId.Value,
                agent.Name,
                loopCount + 1,
                totalToolCalls,
                totalDelegations);

            var modelRequestEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.ModelRequestStarted,
                $"Reiterating with tool results (Iteration {loopCount + 1}).", tenantId);
            modelRequestEvent = await PublishEventAsync(modelRequestEvent, context, cancellationToken);
            yield return modelRequestEvent;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            DebugLog(
                "Execution loop completed. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                runId.Value,
                agent.Name,
                loopCount,
                totalToolCalls,
                totalDelegations);
            // The loop leaves through a break when the model stops asking for tools, and the count grows only at
            // the end of a tool round, so a count at the limit means the model still wanted tools and was stopped.
            var iterationLimitReached = loopCount >= _runtimeLimits.MaxIterations;
            var completedEvent = iterationLimitReached
                ? await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Failed,
                    AgentRunEventType.RunFailed,
                    $"Run stopped: iteration limit ({_runtimeLimits.MaxIterations}) reached.",
                    "MaxIterations reached",
                    data: new { reason = "iteration_limit" })
                : await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.Completed,
                    AgentRunEventType.RunCompleted,
                    $"Run completed for agent '{agent.Name}'.",
                    data: RunCompletedData(finalOutput));
            if (completedEvent is not null)
            {
                yield return completedEvent;
            }
        }
        else
        {
            DebugLog(
                "Execution loop cancelled. RunId={RunId} Agent={AgentName} Iterations={Iterations} TotalToolCalls={TotalToolCalls} TotalDelegations={TotalDelegations}",
                runId.Value,
                agent.Name,
                loopCount,
                totalToolCalls,
                totalDelegations);
            // The supervisor knows why the run stopped (the caller cancelled, or the time limit fired) and ends it.
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // --- Deterministic in-memory loop (for tests and samples without a real model) ---

    /// <summary>
    /// A model can return two calls of one round with the same or a blank id. A call whose id was already used would be
    /// taken for a completed one and receive the earlier call's result, so such a call gets an id of its own.
    /// </summary>
    private static List<FunctionCallContent> NormalizeToolCallIds(List<FunctionCallContent> calls, int iteration)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<FunctionCallContent>(calls.Count);
        for (var index = 0; index < calls.Count; index++)
        {
            var call = calls[index];
            if (string.IsNullOrWhiteSpace(call.CallId) || seen.Contains(call.CallId))
            {
                call = new FunctionCallContent($"call-{iteration}-{index}", call.Name, call.Arguments);
            }

            seen.Add(call.CallId);
            normalized.Add(call);
        }

        return normalized;
    }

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
            ? (await GetAIFunctionsAsync(agent, runId, tenantId, userId, sessionId, cancellationToken))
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
                    AgentRunState.Failed,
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
    private static List<ChatMessage> SanitizeLoadedHistory(List<ChatMessage> history, ToolCallCheckpoint? resumeCheckpoint)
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
                var head = ToolPairSanitizer.Sanitize(history.GetRange(0, history.Count - 1)).ToList();
                head.Add(last);
                return head;
            }
        }

        return ToolPairSanitizer.Sanitize(history).ToList();
    }

    private static AgentRunRequest CreateChildRequest(
        AgentExecutionContext context,
        AgentRunId parentRunId,
        AgentRunId childRunId,
        AgentId targetAgentId,
        string tenantId,
        string userId,
        string task,
        AgentRunExecutionMode executionMode = AgentRunExecutionMode.Auto)
    {
        var currentChain = context.Request.DelegationChain.Count > 0
            ? context.Request.DelegationChain
            : [context.Agent.Id];

        // Deliberately no SessionId: the child receives an explicit, scoped task
        // rather than the parent's full chat history.
        return new AgentRunRequest(targetAgentId, task)
        {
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
            ParentModelId = context.Agent.ModelId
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
        System.Diagnostics.Activity? parentActivity = null)
    {
        try
        {
            var currentChain = context.Request.DelegationChain.Count > 0
                ? context.Request.DelegationChain
                : [context.Agent.Id];
            var childDepth = context.Request.DelegationDepth + 1;

            if (childDepth > _runtimeLimits.MaxDelegationDepth)
            {
                var reason = $"Delegation to agent '{targetAgentId.Value}' rejected: maximum delegation depth ({_runtimeLimits.MaxDelegationDepth}) exceeded.";
                DebugLog(
                    "Delegation rejected by depth limit. RunId={RunId} Agent={AgentName} TargetAgentId={TargetAgentId} TargetAgent={TargetAgentName} ChildDepth={ChildDepth} MaxDelegationDepth={MaxDelegationDepth}",
                    runId.Value,
                    context.Agent.Name,
                    targetAgentId.Value,
                    targetAgentName,
                    childDepth,
                    _runtimeLimits.MaxDelegationDepth);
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

            if (currentChain.Contains(targetAgentId))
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
                        childRunId = childRunId.Value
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
                    childInput,
                    executionMode);

                // The child's record carries its link to this run from the moment it is created, so an approval given
                // while it is still streaming resumes it correlated, on any node. The answer of this first run is kept
                // locally; a resumed child's answer is read back from its event log.
                var answerText = new System.Text.StringBuilder();

                var childStatus = AgentRunState.Failed;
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
                    // A child paused for approval ends its stream without a terminal event, so
                    // its stored state is the only signal of the pause.
                    var childRecord = await _runStore.GetAsync(childRunId, tenantId, cancellationToken);
                    if (childRecord?.State == AgentRunState.WaitingForApproval)
                    {
                        childStatus = AgentRunState.WaitingForApproval;
                        pendingChildCallId = childRecord.ToolCallCheckpoint?.WaitingForApprovalCallId;
                    }
                }

                if (childStatus == AgentRunState.WaitingForApproval)
                {
                    // The child has not finished, so this run cannot have its answer yet. The child waits until it is
                    // resumed or cancelled on its own run, and the caller pauses this run until then.
                    DebugLog(
                        "Delegated child paused for approval. ParentRunId={ParentRunId} ChildRunId={ChildRunId} PendingToolCallId={PendingToolCallId} TargetAgent={TargetAgentName}",
                        runId.Value,
                        childRunId.Value,
                        pendingChildCallId,
                        targetAgentName);

                    var waitingReport =
                        $"Delegation to agent '{targetAgentName}' is waiting for approval of tool call '{pendingChildCallId}' in child run {childRunId.Value}. The result is not available yet.";
                    var waitingEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                        $"Delegation to agent '{targetAgentId.Value}' is waiting for approval.", tenantId)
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

                    return new DelegationOutcome(targetAgentId, childRunId, AgentRunState.WaitingForApproval, waitingReport);
                }

                var answer = answerText.ToString();
                if (childStatus == AgentRunState.Completed && string.IsNullOrWhiteSpace(answer))
                {
                    childStatus = AgentRunState.Failed;
                    answer = $"Delegated agent '{targetAgentName}' completed without returning a response. The requested work has not been confirmed.";
                }
                else if (childStatus == AgentRunState.Failed && string.IsNullOrWhiteSpace(answer))
                {
                    answer = string.IsNullOrWhiteSpace(childFailureMessage)
                        ? $"Delegated agent '{targetAgentName}' failed without returning a response. The requested work has not been confirmed."
                        : $"Delegated agent '{targetAgentName}' failed: {childFailureMessage}";
                }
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
                    $"Delegation to agent '{targetAgentId.Value}' {(outcome.IsError ? "failed" : "completed")}.", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId,
                        targetAgentId = targetAgentId.Value,
                        targetAgentName,
                        toolName = $"delegate_to_{targetAgentName}",
                        childRunId = childRunId.Value,
                        status = childStatus.ToString(),
                        isError = outcome.IsError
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
                await FinishAsync(childRunId, tenantId, AgentRunState.Failed, AgentRunEventType.RunFailed, ex.Message, ex.Message);

                var failedEvent = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.DelegationCompleted,
                    $"Delegation to agent '{targetAgentId.Value}' failed.", tenantId)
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

    /// <summary>
    /// Stamps <see cref="AgentRunEvent.RootRunId"/>/<see cref="AgentRunEvent.ParentRunId"/>
    /// from the delegation correlation carried on <paramref name="context"/>'s
    /// request before publishing, then returns the enriched
    /// event so the caller yields the same correlated instance it just
    /// published rather than the bare one it built.
    /// </summary>
    private async ValueTask<AgentRunEvent> PublishEventAsync(AgentRunEvent runEvent, AgentExecutionContext context, CancellationToken cancellationToken)
    {
        var enrichedEvent = EnrichForRun(runEvent, context);

        await PublishFencedAsync(enrichedEvent, cancellationToken);
        await RunHooksAsync(enrichedEvent, context, cancellationToken);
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
            var parallelBatch = boundedToolIds.Take(Math.Min(_runtimeLimits.MaxParallelToolCalls, boundedToolIds.Length)).ToArray();
            var invocations = parallelBatch
                .Select((toolCall, index) => InvokeToolCallAsync(
                    toolCall,
                    toolUseIds[index],
                    agent,
                    eligible,
                    runId,
                    tenantId,
                    userId,
                    sessionId,
                    delegation,
                    cancellationToken).AsTask())
                .ToArray();

            return await Task.WhenAll(invocations);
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
            FromDeterministicPlan = true
        };
        var prepared = await _toolPipeline.PrepareAsync(
            new ToolCallRequest(context, ToolCallOrigin.DeterministicPlan)
            {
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
            () => ResolveDelegationTargetsAsync(agent, tenantId, userId, cancellationToken).AsTask());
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
            ParentModelId = delegation.Context.Agent.ModelId
        };
        if (!await _toolExposurePolicy.CanRunAgentAsync(target, invocation, cancellationToken))
        {
            return Error($"Authorization denied: the requesting user is not permitted to execute delegated agent '{target.Name}'.");
        }

        if (Interlocked.Increment(ref delegation.Started) > _runtimeLimits.MaxChildAgents)
        {
            return Error($"Delegation rejected: max child agents ({_runtimeLimits.MaxChildAgents}) reached.");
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
        int maxCalls,
        AgentExecutionUsage usage,
        RunSequencer seq) : IAgentToolGateway, ICliToolCallObserver
    {
        public const string DelegateToolName = "delegate_to_agent";
        private const int MaxDelegationTaskCharacters = 8000;

        private int _calls;
        private int _delegations;
        private int _refused;

        // The profile's limit can never lift the runtime's own cap on child agents.
        private int EffectiveLimit => Math.Min(usage.DelegationLimit, runtime._runtimeLimits.MaxChildAgents);

        public System.Collections.Concurrent.ConcurrentQueue<BridgedCall> Calls { get; } = new();

        // The workspace gateway handles its own operations; through these two members they still count against the run's
        // tool-call limit and are published like any other bridged call.
        public bool TryAdmit() => Interlocked.Increment(ref _calls) <= maxCalls;

        public void Record(string callId, string toolName, string summary, bool isError) =>
            Calls.Enqueue(new BridgedCall(callId, toolName, summary, isError));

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
            var task = _targets ??= runtime.ResolveDelegationTargetsAsync(agent, tenantId, userId, cancellationToken).AsTask();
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

        private async ValueTask<IReadOnlyList<ToolDescriptor>> ListHostToolsAsync(CancellationToken cancellationToken)
        {
            var eligible = new List<ToolDescriptor>();
            if (runtime._toolRegistry is null) return eligible;
            var names = agent.Tools.Select(tool => tool.Name).ToList();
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
                var descriptor = await runtime.ResolveToolDescriptorAsync(agent, name, tenantId, cancellationToken);
                if (descriptor is null) continue;
                // Only calls that need no human decision and have no effect beyond reading.
                if (descriptor.Risk != ToolRisk.ReadOnly || descriptor.EffectiveRequiresApproval) continue;
                if (!await runtime.ShouldExposeToolAsync(descriptor, tenantId, userId, cancellationToken)) continue;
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

            var context = new ToolInvocationContext(callId, toolName, argumentsJson, runId, tenantId)
            {
                UserId = userId,
                SessionId = sessionId
            };
            var prepared = await runtime._toolPipeline.PrepareAsync(
                new ToolCallRequest(context, ToolCallOrigin.CliBridge)
                {
                    Agent = agent,
                    VisibleToolNames = eligible.Select(tool => tool.Name).ToArray(),
                    MaxInlineCharacters = runtime._contextOptions.MaxToolResponseCharacters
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
                // The detail stays in the host; the CLI only learns that the tool failed.
                return Record($"Tool '{toolName}' failed.", true);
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
                && (call.ToolName == RetrievalCitationParser.ToolName ? RetrievalCitationParser.Parse(call.Text)
                    : call.ToolName == RetrievalCitationParser.DocumentSearchToolName ? RetrievalCitationParser.ParseDocumentSearch(call.Text)
                    : null) is { Count: > 0 } citations)
            {
                var cited = CreateEvent(runId, await seq.NextAsync(), AgentRunEventType.CitationsRecorded,
                    $"Recorded {citations.Count} citation(s) from '{call.ToolName}' ({call.CallId}).", tenantId)
                    with
                {
                    Data = new
                    {
                        toolCallId = call.CallId,
                        toolName = call.ToolName,
                        citations = citations.Select(c => new
                        {
                            documentId = c.DocumentId,
                            chunkIndex = c.ChunkIndex,
                            title = c.Title,
                            sectionPath = c.SectionPath,
                            pages = c.Pages,
                            contentSha256 = c.ContentSha256
                        }).ToArray()
                    }
                };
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

    /// <summary>
    /// Memoizes per-message token estimates for one model loop. Messages are
    /// only mutated before they are appended to the transcript, so an entry
    /// stays valid for the life of the run; the cache is keyed by instance.
    /// </summary>
    private sealed class MessageTokenLedger(ITokenCounter tokenCounter)
    {
        private readonly Dictionary<ChatMessage, int> _tokensByMessage = new(ReferenceEqualityComparer.Instance);

        public int CountTokens(IReadOnlyList<ChatMessage> messages)
        {
            var total = 0;
            foreach (var message in messages)
            {
                if (!_tokensByMessage.TryGetValue(message, out var tokens))
                {
                    tokens = tokenCounter.CountTokens([message]);
                    _tokensByMessage[message] = tokens;
                }

                total += tokens;
            }

            return total;
        }
    }

    private sealed class ObservedTokenCounter(ITokenCounter inner, Action<int> onListCount) : ITokenCounter
    {
        public string? ProviderName => inner.ProviderName;

        public string? ModelId => inner.ModelId;

        public int CountTokens(IReadOnlyList<ChatMessage> messages)
        {
            onListCount(messages.Count);
            return inner.CountTokens(messages);
        }

        public int CountTokens(string text) => inner.CountTokens(text);
    }

    private static bool IsPartialUsage(ChatResponseUpdate update, UsageContent usage)
        => update.AdditionalProperties?.ContainsKey("lari.usage.partial") == true
            || usage.AdditionalProperties?.ContainsKey("lari.usage.partial") == true;

    private static FunctionCallContent ToFunctionCallContent(
        ToolCallCheckpointEntry checkpoint)
    {
        IDictionary<string, object?>? arguments = null;
        if (!string.IsNullOrWhiteSpace(checkpoint.ArgumentsJson))
        {
            try
            {
                arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                    checkpoint.ArgumentsJson);
            }
            catch (JsonException)
            {
                // The original call is still represented in the checkpoint;
                // the normal validation/invocation path will report malformed
                // arguments instead of failing resume while rebuilding it.
            }
        }

        return new FunctionCallContent(
            checkpoint.CallId,
            checkpoint.ToolName,
            arguments);
    }

    private static ToolExecutionPlan? ParseToolPlan(string input)
    {
        if (input.StartsWith("tool-seq:", StringComparison.OrdinalIgnoreCase))
        {
            var ids = SplitToolCalls(input["tool-seq:".Length..]);
            return new ToolExecutionPlan("sequential", ids);
        }

        if (input.StartsWith("tool-parallel:", StringComparison.OrdinalIgnoreCase))
        {
            var ids = SplitToolCalls(input["tool-parallel:".Length..]);
            return new ToolExecutionPlan("parallel", ids);
        }

        return null;
    }

    private static IReadOnlyList<string> SplitToolCalls(string input)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var depth = 0;
        var inQuotes = false;
        var escapeNext = false;

        foreach (var ch in input)
        {
            if (escapeNext)
            {
                current.Append(ch);
                escapeNext = false;
                continue;
            }

            if (ch == '\\')
            {
                current.Append(ch);
                escapeNext = true;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
                continue;
            }

            if (!inQuotes)
            {
                if (ch == '{' || ch == '[')
                {
                    depth++;
                }
                else if (ch == '}' || ch == ']')
                {
                    depth = Math.Max(0, depth - 1);
                }
                else if (ch == ',' && depth == 0)
                {
                    var token = current.ToString().Trim();
                    if (token.Length > 0)
                    {
                        tokens.Add(token);
                    }

                    current.Clear();
                    continue;
                }
            }

            current.Append(ch);
        }

        var finalToken = current.ToString().Trim();
        if (finalToken.Length > 0)
        {
            tokens.Add(finalToken);
        }

        return tokens;
    }

    private static AgentRunEvent CreateEvent(
        AgentRunId runId, long sequence, AgentRunEventType type, string message, string tenantId)
        => new(type, message, DateTimeOffset.UtcNow)
        {
            RunId = runId,
            TenantId = tenantId,
            Sequence = sequence
        };

    private async ValueTask<AgentRunEvent?> CreateSkillEventAsync(
        AgentRunId runId,
        RunSequencer sequence,
        AgentDefinition agent,
        string tenantId,
        string toolName,
        IDictionary<string, object?>? arguments,
        string response,
        CancellationToken cancellationToken)
    {
        if (toolName == SkillTools.SearchSkillsToolName)
        {
            var query = GetStringArgument(arguments, "query") ?? string.Empty;
            var matchedKeys = response
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith("- ", StringComparison.Ordinal))
                .Select(line => line[2..].Split(':', 2)[0].Trim())
                .Where(key => key.Length > 0)
                .ToArray();
            return CreateEvent(
                runId,
                await sequence.NextAsync(),
                AgentRunEventType.SkillSearchPerformed,
                $"Skill search completed for query '{query}'.",
                tenantId) with
            {
                Data = new { query, matchedKeys }
            };
        }

        if (toolName != SkillTools.ReadSkillToolName)
        {
            return null;
        }

        var key = GetStringArgument(arguments, "key")?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (SkillTools.IsConversationLimitRefusal(response))
        {
            // The skill was not activated, so there is nothing to announce.
            return null;
        }

        var binding = agent.SkillBindings.FirstOrDefault(candidate =>
            candidate.IsEnabled
            && string.Equals(candidate.SkillKey, key, StringComparison.OrdinalIgnoreCase));
        var skill = binding is null
            ? null
            : await _skillCatalog.GetAsync(key, tenantId, cancellationToken);
        if (binding is null || skill is null || !skill.IsEnabled)
        {
            return null;
        }

        var grantedToolNames = binding.ToolOverride is { Count: > 0 } toolOverride
            ? skill.AllowedTools.Intersect(toolOverride, StringComparer.OrdinalIgnoreCase).ToArray()
            : skill.AllowedTools.ToArray();
        return CreateEvent(
            runId,
            await sequence.NextAsync(),
            AgentRunEventType.SkillActivated,
            $"Skill '{skill.Key}' activated.",
            tenantId) with
        {
            Data = new { skillKey = skill.Key, grantedToolNames }
        };
    }

    private void DebugLog(string message, params object?[] args)
    {
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
        {
            _logger.LogDebug(message, args);
        }
    }

    /// <summary>Marks an exception the runtime has already logged, so the run end and the background dispatch do not log it again.</summary>
    private const string LoggedKey = "lari.logged";

    /// <summary>
    /// A failure that comes from the provider, the model or the caller's own request rather than from a defect in the host: a
    /// <see cref="LariException"/> of any category but <see cref="LariErrorCategory.InternalError"/> (rate limit, quota, 400, 402, ...)
    /// a stalled stream and a module that is off or not configured for the tenant. It is an operational event: a Warning without a stack trace.
    /// </summary>
    private static bool IsOperationalFailure(Exception exception)
        => FailureClassification.Classify(exception) is FailureLogKind.Operational or FailureLogKind.ModuleRefusal;

    /// <summary>
    /// Logs a failed run once: a Warning (no stack trace, with the category) for an operational failure, an Error with the exception for
    /// an unexpected one. The exception is marked, so a later call for the same exception writes nothing.
    /// </summary>
    private void LogRunFailureOnce(Exception exception, string message, params object?[] args)
    {
        if (exception.Data.Contains(LoggedKey))
        {
            return;
        }

        exception.Data[LoggedKey] = true;
        if (!IsOperationalFailure(exception))
        {
            ErrorLog(exception, message, args);
            return;
        }

        var category = exception is LariException lari ? lari.Category.ToString() : exception.GetType().Name;
        _logger?.LogWarning(message + " Category={Category} Reason={Reason}", [.. args, category, exception.Message]);
    }

    /// <summary>A tool that failed because of what the model sent (invalid arguments) or an operational failure (a module that is off, a provider refusal) is a Warning without a stack trace; any other failure is an Error.</summary>
    private void ToolFailureLog(Exception error, string message, params object?[] args)
    {
        if (error is ArgumentException || IsOperationalFailure(error))
        {
            _logger?.LogWarning(message + " Reason={Reason}", [.. args, error.Message]);
            return;
        }

        ErrorLog(error, message, args);
    }

    private void ErrorLog(Exception exception, string message, params object?[] args)
    {
        if (_logger?.IsEnabled(LogLevel.Error) == true)
        {
            _logger.LogError(exception, message, args);
        }
    }

    private static int GetStringArgumentLength(
        IDictionary<string, object?>? arguments,
        string argumentName)
        => arguments is not null
            && arguments.TryGetValue(argumentName, out var value)
            && value is not null
            ? value.ToString()?.Length ?? 0
            : 0;

    private static string? GetStringArgument(
        IDictionary<string, object?>? arguments,
        string argumentName)
        => arguments is not null
            && arguments.TryGetValue(argumentName, out var value)
            && value is not null
            ? value.ToString()
            : null;

    private static IEnumerable<string> ChunkResponse(string input)
    {
        var response = $"Echo: {input}";
        for (var i = 0; i < response.Length; i += 8)
        {
            yield return response[i..Math.Min(i + 8, response.Length)];
        }
    }

    /// <summary>
    /// Applies the atomic $inc (<see cref="IChatSessionStore.IncrementUsageAsync"/>) to the session's usage/cost cache without the caller waiting on it. Deliberately fire-and-forget: the increment is still atomic
    /// and correct whenever it lands, it just doesn't sit in the hot path
    /// deciding whether this call may proceed (that decision already happened,
    /// using the cache snapshot read before this was dispatched). Failures are
    /// logged, not thrown — a lagging/missed cache update degrades to "budget
    /// projection is a little more stale," not a broken run.
    /// </summary>
    private async Task UpdateSessionUsageCacheAsync(
        Guid sessionId,
        string tenantId,
        string providerName,
        string modelId,
        TokenUsage usageDelta,
        decimal costDelta,
        string? currency,
        bool unpriced = false)
    {
        try
        {
            await _sessionStore!.IncrementUsageAsync(
                sessionId, tenantId, providerName, modelId, usageDelta, costDelta, currency, CancellationToken.None);
            if (unpriced)
            {
                await _sessionStore.IncrementUnpricedCallsAsync(
                    sessionId, tenantId, providerName, modelId, 1, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to update the usage/cost cache for session {SessionId}; the durable ledger entry was " +
                "already recorded, so no accounting data is lost, but budget projections for this session may " +
                "read a stale total until a future commit succeeds.",
                sessionId);
        }
    }

    /// <summary>
    /// The session a delegated child's usage belongs to: the parent's (the child has no session of its own), or <c>null</c> for any
    /// other run.
    /// </summary>
    private static Guid? ParentSessionOf(AgentRunRequest request)
        => request.ParentRunId is not null
            && string.IsNullOrEmpty(request.SessionId)
            && Guid.TryParse(request.WorkspaceSessionId, out var parentSession)
                ? parentSession
                : null;

    private sealed record ToolExecutionPlan(string Mode, IReadOnlyList<string> ToolUseIds);

    // Numbers the events of one run: from the process-wide counter, or from the shared allocator when this run can have a publisher in
    // another process (an agent with a background tool, the one case where a foreign process publishes on the run's stream). The seed is
    // the larger of what the bus and the durable event history hold: the bus forgets a run (its stream expires), and a resume that
    // seeded from the bus alone would renumber from 1 over the stored history.
    // The number of a hook run event: from the shared allocator when the run uses one (an agent with a background tool, where another
    // process publishes on the same stream), else from the process-wide counter of the run that every local publisher draws from.
    private async ValueTask<long> NextHookSequenceAsync(AgentRunId runId, CancellationToken cancellationToken)
    {
        var counter = RunSequenceLedger.Default.For(runId);
        return _sequenceAllocator is { IsShared: true } shared
            ? await shared.NextAsync(runId, counter.Current, cancellationToken)
            : counter.Next();
    }

    private async ValueTask<RunSequencer> SeqForAsync(AgentRunId runId, AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        var last = await _runEventBus.GetLastSequenceAsync(runId, cancellationToken);
        if (_runEventStore is not null)
        {
            last = Math.Max(last, await _runEventStore.GetLastSequenceAsync(runId, cancellationToken));
        }

        var shared = _sequenceAllocator is { IsShared: true } && await MayHaveBackgroundToolAsync(agent, tenantId, cancellationToken)
            ? _sequenceAllocator
            : null;
        return new RunSequencer(runId, RunSequenceLedger.Default.For(runId), last, shared);
    }

    // True when another process can publish events on this agent's runs: it has a background tool (resolved like the model loop
    // resolves them), or skills that can grant one once read. Without a background action service nothing publishes from outside.
    private async ValueTask<bool> MayHaveBackgroundToolAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        if (_backgroundActions is null)
        {
            return false;
        }

        if (agent.SkillBindings.Count > 0)
        {
            return true;
        }

        foreach (var tool in agent.Tools)
        {
            var descriptor = await ResolveToolDescriptorAsync(agent, tool.Name, tenantId, cancellationToken);
            if (descriptor?.ExecutionMode == ToolExecutionMode.Background)
            {
                return true;
            }
        }

        return false;
    }
}
