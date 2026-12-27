using Lari.AI.Runtime.Retrieval.Application;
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

/// <summary>
/// The agent runtime that runs on the chat clients registered in the host, keeping its state in memory.
/// </summary>
public sealed partial class InMemoryAgentRuntime : IAgentRuntime
{
    private readonly UserQuestionOptions _userQuestions;
    private readonly ToolApprovalOptions _toolApprovals;
    private readonly Lari.AI.Core.Agents.Ports.IOutcomeEvaluator _outcomeEvaluator;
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
    private readonly Lari.AI.Runtime.Webhooks.RunWebhookPublisher? _webhookPublisher;
    private readonly RunOwnershipRegistry _runOwnerships;
    private readonly IChatSessionStore? _sessionStore;
    private readonly IChatMessageStore? _messageStore;
    private readonly ILariAuthorizationService _authorizationService;
    private readonly IPricingService? _pricingService;
    private readonly ICostCalculator _costCalculator;
    private readonly IBudgetService? _budgetService;
    private readonly IRunSpendGate? _runSpendGate;
    private readonly Lari.AI.Core.Identity.Ports.IUserAccessStore? _userAccess;
    private readonly IHookService? _hookService;
    private readonly IPlaceholderTextSubstitutionService _placeholderSubstitution;
    private readonly IRunStepIdempotencyStore _runStepIdempotencyStore;
    private readonly IMemoryContextInjector? _memoryContextInjector;
    private readonly TimeProvider _clock;
    private readonly RuntimeLimits _runtimeLimits;
    private readonly RuntimeContextOptions _contextOptions;
    // Explicit constructor override, if any; otherwise the runtime picks
    // between _extractiveContextCompactor and _summarizingContextCompactor
    // per call based on RuntimeContextBudget.Strategy. See
    // ResolveContextCompactor.
    private readonly IContextCompactor? _contextCompactorOverride;
    private readonly IContextCompactor _extractiveContextCompactor;
    private readonly IContextCompactor _summarizingContextCompactor;
    private readonly ConversationHistorySummarizer _historySummarizer;
    private readonly ModelCatalogLookup _modelCatalog;
    private readonly IUserMediaContentReader? _userMediaContent;
    private readonly Lari.AI.Core.Identity.Ports.ISystemSettingsStore? _systemSettings;
    private readonly Lari.AI.Core.UserMedia.Ports.IImageAnalysisService? _imageAnalysis;
    private readonly Lari.AI.Core.Providers.Ports.IModelAvailabilityService? _modelAvailability;
    private readonly IAgentFileStore? _agentFileStore;
    private readonly IContextLengthExceededDetector _contextLengthExceededDetector;
    private readonly IUsageLedgerWriter? _ledgerWriter;
    private readonly ILogger<InMemoryAgentRuntime>? _logger;
    private readonly IReadOnlyList<Lari.AI.Core.Conversations.Ports.ITurnFactsProvider> _turnFactsProviders;
    private readonly Lari.AI.Core.Plans.Ports.IWorkPlanStore? _workPlans;
    private readonly IReadOnlyList<Lari.AI.Core.Tools.Ports.IApprovalChangeSource> _approvalChangeSources;
    private readonly IReadOnlyList<Lari.AI.Core.Tools.Ports.IApprovalPreviewSource> _approvalPreviewSources;

    // The durable event history (a second source for the sequence seed, see SeqForAsync) and the shared allocator, both null when the
    // host registered none: the runtime then seeds from the bus alone and counts in process.
    private readonly IAgentRunEventStore? _runEventStore;
    // Null when the host registered none: the runtime then writes its own messages in the language of the run's user.
    private readonly IRuntimeNoticeLocalizer? _noticeLocalizer;
    private readonly Lari.AI.Core.Identity.Ports.IUserPreferencesStore? _userPreferences;
    private readonly IRunEventSequenceAllocator? _sequenceAllocator;
    private readonly Lari.AI.Runtime.Conversations.LargeInput.ILargeInputStore? _largeInputStore;
    private readonly BillingOptions _billingOptions;
    private readonly Lari.AI.Runtime.Observability.Application.ModelCallTelemetry _modelTelemetry;

    // (provider, model) pairs already warned about as unpriced, so a model is reported once per process.
    private static readonly ConcurrentDictionary<string, byte> UnpricedModelsWarned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The most chat messages loaded as history for an external CLI or backend agent (the context limit of its profile applies on top).</summary>
    private const int ExternalAgentHistoryMessages = 500;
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
        IUserMediaContentReader? userMediaContent = null,
        IAgentFileStore? agentFileStore = null,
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
        IRunEventSequenceAllocator? sequenceAllocator = null,
        IRuntimeNoticeLocalizer? noticeLocalizer = null,
        UserQuestionOptions? userQuestionOptions = null,
        ToolApprovalOptions? toolApprovalOptions = null,
        Lari.AI.Runtime.Webhooks.RunWebhookPublisher? webhookPublisher = null,
        Lari.AI.Core.Identity.Ports.ISystemSettingsStore? systemSettings = null,
        Lari.AI.Core.UserMedia.Ports.IImageAnalysisService? imageAnalysis = null,
        Lari.AI.Core.Providers.Ports.IModelAvailabilityService? modelAvailability = null,
        TimeProvider? timeProvider = null,
        Lari.AI.Core.Prompts.Ports.IPromptCatalog? promptCatalog = null,
        Lari.AI.Core.Identity.Ports.IUserPreferencesStore? userPreferences = null,
        Lari.AI.Core.Guardrails.Ports.IGuardrailEvaluator? guardrails = null,
        Lari.AI.Core.Agents.Ports.IOutcomeEvaluator? outcomeEvaluator = null,
        Lari.AI.Core.Plans.Ports.IWorkPlanStore? workPlans = null,
        Lari.AI.Core.Retrieval.Ports.IRagCatalogStore? ragCatalog = null,
        IRunSpendGate? runSpendGate = null,
        Lari.AI.Core.Identity.Ports.IUserAccessStore? userAccess = null,
        IEnumerable<Lari.AI.Core.Runs.Ports.IUserQuestionGuard>? userQuestionGuards = null,
        IEnumerable<Lari.AI.Core.Tools.Ports.IApprovalChangeSource>? approvalChangeSources = null,
        IEnumerable<Lari.AI.Core.Tools.Ports.IApprovalPreviewSource>? approvalPreviewSources = null,
        IEnumerable<Lari.AI.Core.Conversations.Ports.ITurnFactsProvider>? turnFactsProviders = null,
        Lari.AI.Core.Runs.Domain.RunChannelMarks? runChannels = null)
    {
        _runChannels = runChannels ?? new Lari.AI.Core.Runs.Domain.RunChannelMarks();
        _turnFactsProviders = [.. turnFactsProviders ?? []];
        _userQuestionGuards = [.. userQuestionGuards ?? []];
        _approvalChangeSources = [.. approvalChangeSources ?? []];
        _approvalPreviewSources = [.. approvalPreviewSources ?? []];
        _userAccess = userAccess;
        _runSpendGate = runSpendGate;
        _ragCatalog = ragCatalog;
        _workPlans = workPlans;
        _userPreferences = userPreferences;
        _guardrails = guardrails;
        _clock = timeProvider ?? TimeProvider.System;
        _systemSettings = systemSettings;
        _imageAnalysis = imageAnalysis;
        _modelAvailability = modelAvailability;
        _webhookPublisher = webhookPublisher;
        _userQuestions = userQuestionOptions ?? new UserQuestionOptions();
        _toolApprovals = toolApprovalOptions ?? new ToolApprovalOptions();
        _noticeLocalizer = noticeLocalizer;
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
        _outcomeEvaluator = outcomeEvaluator ?? new ChatClientOutcomeEvaluator(_chatClientProvider);
        _toolRegistry = toolRegistry ?? new InMemoryToolRegistry(_agentRegistry);
        _toolInvoker = toolInvoker ?? new DefaultToolInvoker(_toolRegistry as InMemoryToolRegistry);
        _runStore = runStore ?? new InMemoryRunStore();
        _runEventBus = runEventBus ?? new InMemoryRunEventBus();
        _runtimeLimits = runtimeLimits ?? RuntimeLimits.Default;
        _contextOptions = contextOptions ?? new RuntimeContextOptions();
        _contextCompactorOverride = contextCompactor;
        _extractiveContextCompactor = new ExtractiveContextCompactor();
        _summarizingContextCompactor = new SummarizingContextCompactor(
            _chatClientProvider,
            summarizationTimeout: _contextOptions.UnifiedSummaries ? _contextOptions.HistorySummaryTimeout : null,
            usageRecorder: modelCallUsageRecorder, prompts: promptCatalog,
            unifiedSummaries: _contextOptions.UnifiedSummaries, sectionedSummaries: _contextOptions.SectionedSummaries)
        {
            SummaryCheck = (summary, tenant, token) => GuardSummaryAsync(summary, tenant, ModelCallUsageScope.Current?.AgentId, token),
        };
        _historySummarizer = new ConversationHistorySummarizer(
            modelCallUsageRecorder, logger, promptCatalog, _contextOptions.SectionedSummaries);
        _modelCatalog = new ModelCatalogLookup(logger);
        _userMediaContent = userMediaContent;
        _agentFileStore = agentFileStore;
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
                _runtimeLimits,
                beforeToolHooks: guardrails is null ? null : [new Lari.AI.Runtime.Guardrails.GuardrailBeforeToolHook(guardrails)],
                guardrails: guardrails);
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

    private readonly Lari.AI.Core.Retrieval.Ports.IRagCatalogStore? _ragCatalog;
    private readonly Lari.AI.Core.Runs.Ports.IUserQuestionGuard[] _userQuestionGuards;

    /// <summary>The agent's collection names a prompt may carry: a run pinned to a scope never names a collection of another.</summary>
    private async ValueTask<IReadOnlyList<string>> VisibleKnowledgeBasesAsync(
        AgentDefinition agent, string tenantId, string? runScope, CancellationToken cancellationToken)
    {
        if (_ragCatalog is null || string.IsNullOrWhiteSpace(runScope) || agent.KnowledgeBases.Count == 0)
        {
            return [.. agent.KnowledgeBases];
        }

        var collections = await _ragCatalog.ListCollectionsAsync(tenantId, cancellationToken);
        return agent.KnowledgeBases.Where(configured =>
        {
            var referred = collections.Where(collection => DefaultAgentKnowledgeBaseResolver.Refers(configured, collection)).ToList();
            return referred.Count == 0
                || referred.Any(collection => Lari.AI.Core.Retrieval.Domain.KnowledgeScope.IsVisible(collection.ScopeLabel, runScope));
        }).ToList();
    }

    private static string DescribeContextOverflow(int instructionTokens, int toolTokens, int conversationTokens, int inputTokenBudget)
        => "Nothing more can be left out without cutting the agent's instructions or the current message. Estimated size: instructions about "
            + $"{instructionTokens} tokens, tool definitions about {toolTokens}, conversation about {conversationTokens}; input budget "
            + $"{inputTokenBudget}. Shorten the system prompt, give the agent fewer tools or use a model with a larger context window. "
            + "If the provider counts many more tokens than this, lower Runtime:Context:DefaultCharactersPerToken.";

    private static string LastUserText(IEnumerable<ChatMessage> messages)
        => messages.LastOrDefault(message => message.Role == ChatRole.User) is { } last ? ContextBudgetManager.MessageText(last) : string.Empty;

    private static int SystemCharacters(IEnumerable<ChatMessage> messages)
        => messages.Where(message => message.Role == ChatRole.System).Sum(message => ContextBudgetManager.MessageText(message).Length);

    private static string CompactionStrategyLabel(CompactionStrategy strategy)
        => strategy switch
        {
            CompactionStrategy.Summarized => "summarized",
            CompactionStrategy.ServerCompaction => "server",
            _ => "extractive"
        };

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

        if (request.TemperatureOverride is { } temperatureOverride
            && (!float.IsFinite(temperatureOverride) || temperatureOverride < 0f || temperatureOverride > 2f))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                temperatureOverride,
                "TemperatureOverride must be a finite value between 0 and 2.");
        }

        var runId = request.RunId.HasValue ? new AgentRunId(request.RunId.Value) : AgentRunId.Create();
        request = request with { RunId = runId.Value };

        // Enforce the run-level wall-clock budget: without it, a hung tool call or a model stream that never
        // completes could run indefinitely. The limit has its own source, so a timeout is told apart from a
        // cancellation by the caller.
        using var segment = BeginActiveSegment(runId, TimeSpan.Zero);
        using var timeoutCts = CreateDurationLimit(TimeSpan.Zero);
        var startedAt = _clock.GetTimestamp();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);

        // Every log line of the run (and of its supervisor) carries run_id, session_id and the keyed user_hash.
        var logScope = RunLogScope.CreateState(
            runId.Value,
            LariDiagnostics.ResolveSessionId(request.SessionId, request.WorkspaceSessionId),
            request.TenantId,
            request.UserId,
            request.AgentId.Value);
        await foreach (var evt in RunLogScope.Wrap(_logger, logScope, SuperviseAsync(
            RunCoreAsync(request, runCts.Token, durationLimit: (timeoutCts, startedAt)),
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

    /// <summary>The final message of a delegated run whose tool call a reviewer rejected, and so of the root run that waits for it.</summary>
    private string RejectionText(string? language, string agentName, string toolName, string? reason, string? decidedBy)
    {
        // The default text does not name the reviewer: all the runtime has is an internal user id. A host localizer gets it in the arguments.
        var text = new System.Text.StringBuilder($"The approval of '{toolName}' was rejected");
        if (!string.IsNullOrWhiteSpace(reason))
        {
            text.Append(" (").Append(reason.Trim().TrimEnd('.')).Append(')');
        }

        text.Append(". '").Append(agentName).Append("' stopped there, and nothing was run for it. Ask again with what should change, or do it yourself.");
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["tool"] = toolName, ["agent"] = agentName };
        if (!string.IsNullOrWhiteSpace(decidedBy))
        {
            arguments["decidedBy"] = decidedBy;
        }

        if (!string.IsNullOrWhiteSpace(reason))
        {
            arguments["reason"] = reason.Trim();
        }

        return LocalizeNotice(language, RuntimeNoticeCodes.DelegatedApprovalRejected, text.ToString(), arguments);
    }

    /// <summary>
    /// The language the user picked, the product default when they picked none, or <see langword="null"/> (English) without a
    /// preferences store. A store failure never breaks the run.
    /// </summary>
    private async ValueTask<string?> ResolveNoticeLanguageAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        if (_userPreferences is null)
        {
            return null;
        }

        try
        {
            var stored = await _userPreferences.GetAsync(tenantId, userId, cancellationToken);
            return stored?.Values.GetValueOrDefault(Lari.AI.Core.Identity.Domain.UserPreferencesPolicy.LanguageKey)
                ?? Lari.AI.Core.Identity.Domain.UserPreferencesPolicy.DefaultLanguage;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "The language preference could not be read; the default language is used.");
            return Lari.AI.Core.Identity.Domain.UserPreferencesPolicy.DefaultLanguage;
        }
    }

    /// <summary>
    /// The text of a runtime message: the host localizer's when one is registered, else the built-in text of the language, else
    /// the English default.
    /// </summary>
    private string LocalizeNotice(string? language, string code, string defaultText, IReadOnlyDictionary<string, string> arguments)
    {
        var notice = new RuntimeNotice(code, defaultText, arguments) { Language = language };
        if (_noticeLocalizer is null)
        {
            return BuiltInRuntimeNotices.Localize(notice) ?? defaultText;
        }

        try
        {
            var localized = _noticeLocalizer.Localize(notice);
            return string.IsNullOrWhiteSpace(localized) ? defaultText : localized;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A broken localizer must not break the run: the English text is always a valid message.
            _logger?.LogWarning(exception, "The runtime notice localizer failed for {Code}; the English text is used.", code);
            return defaultText;
        }
    }

    private string LimitNotice(string? language, string code, string defaultText, object limit)
        => LocalizeNotice(
            language,
            code,
            defaultText,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["limit"] = Convert.ToString(limit, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            });

    /// <summary>The message that asks the model for its closing answer once a limit stopped the run.</summary>
    private static string ClosingInstruction(
        string limitMessage,
        IReadOnlyDictionary<string, int> successfulCalls,
        IReadOnlyList<string> dataChangingCalls)
    {
        var text = new System.Text.StringBuilder();
        text.Append("System notice: ").Append(limitMessage).Append(" No more tools can be used in this run. ");
        text.Append("Write your final answer to the user now, without calling any tool: say what was done, ");
        text.Append("name every record you created or changed with its id when you know it, say what is still missing, ");
        text.Append("and say what the user can ask next. Do not offer to continue in this run, and do not recreate anything that was already created.");
        if (dataChangingCalls.Count > 0)
        {
            text.Append(" Calls that changed data in this run: ").Append(string.Join(", ", dataChangingCalls)).Append('.');
        }
        else if (successfulCalls.Count > 0)
        {
            text.Append(" Tools that completed in this run: ").Append(string.Join(", ", successfulCalls.Select(call => $"{call.Key} x{call.Value}"))).Append('.');
        }

        return text.ToString();
    }

    /// <summary>The runtime's own closing text, used when the closing model call gave none: what stopped the run and what it did.</summary>
    private string LimitFallbackText(
        string? language,
        string limitMessage,
        IReadOnlyDictionary<string, int> successfulCalls,
        IReadOnlyList<string> dataChangingCalls)
    {
        const string unfinished = " The request was not finished.";
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = limitMessage };
        if (dataChangingCalls.Count > 0)
        {
            var calls = arguments["calls"] = string.Join(", ", dataChangingCalls);
            return LocalizeNotice(
                language,
                RuntimeNoticeCodes.LimitUnfinishedAfterChanges,
                $"{limitMessage}{unfinished} Calls that changed data before the stop: {calls}. Check them before asking again, so nothing is created twice.",
                arguments);
        }

        if (successfulCalls.Count > 0)
        {
            var tools = arguments["tools"] = string.Join(", ", successfulCalls.Select(call => $"{call.Key} x{call.Value}"));
            return LocalizeNotice(
                language,
                RuntimeNoticeCodes.LimitUnfinishedAfterReads,
                $"{limitMessage}{unfinished} Tools that completed before the stop: {tools}. Nothing else is known to have changed.",
                arguments);
        }

        return LocalizeNotice(
            language,
            RuntimeNoticeCodes.LimitUnfinishedNothingDone,
            $"{limitMessage}{unfinished} No tool had completed, so nothing was changed.",
            arguments);
    }

    private sealed record RunLoopUsage(int Iterations, int ToolCalls, string? Reason);

    // The name of the limit as the cappedBy field and the lari.run.capped metric give it.
    private static string CappedBy(string reason) => reason switch
    {
        "iteration_limit" => "iterations",
        "tool_call_limit" => "tool_calls",
        "root_iteration_limit" => "root_iterations",
        "root_tool_call_limit" => "root_tool_calls",
        "cost_limit" => "cost",
        _ => reason
    };

    /// <summary>
    /// The data of a <c>RunCompleted</c> event: the final response of the run, clipped to the same 4,000 characters as the
    /// <c>RunStarted</c> input (the chat keeps the whole text), with its full length and a clipped flag. A run that ended
    /// without a response has no data. The clip is applied here, before the event is persisted or published; the text is never
    /// copied into a span attribute or a log entry.
    /// </summary>
    private static object? RunCompletedData(string? output, string? finishReason = null, IReadOnlyList<RetrievedCitation>? retrieved = null, RunLoopUsage? loop = null)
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
        // Also true for an answer the model did not finish: it was cut at its output or context limit.
        var truncated = output.Length > MaxRunStartedInputCharacters || IsCutOff(finishReason);
        if (retrieved is not { Count: > 0 })
        {
            return new
            {
                output = clip,
                outputCharacters = output.Length,
                outputTruncated = truncated,
                iterations = loop?.Iterations,
                toolCalls = loop?.ToolCalls,
                reason = loop?.Reason,
                cappedBy = loop?.Reason is { } answered ? CappedBy(answered) : null
            };
        }

        // Matched against the whole answer, not the clipped copy. CitationsRecorded says what was retrieved; this says what of it
        // the answer named.
        return new
        {
            output = clip,
            outputCharacters = output.Length,
            outputTruncated = truncated,
            retrievedSourceCount = retrieved.Count,
            citedSources = AnswerCitationRule.Select(output, retrieved).Select(SourceData).ToArray(),
            iterations = loop?.Iterations,
            toolCalls = loop?.ToolCalls,
            reason = loop?.Reason,
            cappedBy = loop?.Reason is { } capped ? CappedBy(capped) : null
        };
    }

    // A passage as the run events carry it: where it came from and a hash, never the text.
    private static object SourceData(RetrievedCitation c) => new
    {
        documentId = c.DocumentId,
        chunkIndex = c.ChunkIndex,
        title = c.Title,
        sectionPath = c.SectionPath,
        pages = c.Pages,
        contentSha256 = c.ContentSha256
    };

    // Every passage the run retrieved: what this execution saw plus, for a run that resumed, what was stored before it paused.
    private async ValueTask<IReadOnlyList<RetrievedCitation>> RetrievedByRunAsync(
        string tenantId, AgentRunId runId, IReadOnlyList<RetrievedCitation> seen, bool resumed, CancellationToken cancellationToken)
    {
        var earlier = resumed && _runEventStore is not null
            ? AnswerCitationRule.FromEvents(await _runEventStore.GetByRunAsync(tenantId, runId, 0, cancellationToken), runId)
            : [];
        return AnswerCitationRule.Distinct(earlier.Concat(seen));
    }

    // A chat client that passes the provider's own stop reason through may report a full context window this way.
    private static bool IsCutOff(string? finishReason) =>
        string.Equals(finishReason, ChatFinishReason.Length.Value, StringComparison.OrdinalIgnoreCase)
        || string.Equals(finishReason, "model_context_window_exceeded", StringComparison.OrdinalIgnoreCase);

    // Appended to the answer of a delegated agent that was cut off, so the agent that asked does not read it as whole.
    private const string CutOffAnswerNote = "\n\n[This answer was cut off at the agent's output limit and is incomplete.]";

    private const string OutputLimitReason = "output_limit_reached";
    private const string OutputLimitMessage =
        "The model reached its output token limit before producing an answer or a tool call, so nothing was completed. "
        + "Raise the maximum output tokens, lower the reasoning effort or ask for less at once; retrying unchanged is likely to end the same way.";

    /// <summary>Most characters of answer text held back before they are published (<c>RuntimeLimits.OutputDeltaCoalesceInterval</c>).</summary>
    private const int OutputDeltaCoalesceMaxCharacters = 2048;

    private const string BudgetEventPublishedKey = "lari.budgetEventPublished";

    /// <summary>Marks an exception that came out of the model stream: its run is ended with a <c>RunFailed</c> event.</summary>
    private const string ModelStreamFailureKey = "lari.modelStreamFailure";

    /// <summary>Marks a stream failure that came after some of the answer text was shown; the value is how many characters were.</summary>
    private const string PartialOutputKey = "lari.partialOutputCharacters";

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
            if (run is null || AgentRunTransitions.IsPaused(run.State))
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
                // Capped by the duration limit; the state stays TimedOut.
                LariDiagnostics.RecordRunCapped(run.AgentName ?? run.AgentId.Value.ToString(), "duration");
                return (false, await FinishAsync(
                    runId,
                    tenantId,
                    AgentRunState.TimedOut,
                    AgentRunEventType.RunFailed,
                    "Run exceeded its maximum execution duration.",
                    "MaxExecutionDuration reached",
                    data: new { reason = "timed_out", cappedBy = "duration" }));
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
                data: failure.Data[PartialOutputKey] is int shown
                    ? new { reason = "stream_interrupted", partialOutput = true, partialOutputCharacters = shown, canContinue = true }
                    : null,
                failureReason: RunFailureReasons.FromException(failure),
                error: AgentRunError.FromException(failure)));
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
}
