using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>Composes the generic in-process agent execution services provided by Runtime.</summary>
public static class AgentExecutionRuntimeServiceExtensions
{
    /// <summary>
    /// Registers the in-process agent runtime, context limits, local workspace and file stores,
    /// cleanup workers, and the default tool-exposure policy from host configuration.
    /// Persistence ports, authentication, providers, tools, and module extensions remain the
    /// responsibility of the executable host.
    /// </summary>
    /// <remarks>
    /// Existing host registrations are preserved. The selected workspace directory is exposed as
    /// <see cref="IAgentWorkspaceDirectory"/> so hosts can register their own tools against the
    /// same tenant-scoped filesystem layout.
    /// </remarks>
    public static IServiceCollection AddLariAgentExecutionRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var contextConfiguration = configuration.GetSection("Runtime:Context");
        var toolsConfiguration = configuration.GetSection("Runtime:Tools");
        var limitsConfiguration = configuration.GetSection("Runtime:Limits");
        var agentWorkingDirectory = Path.GetFullPath(
            configuration["Agent:WorkingDirectory"] ?? Directory.GetCurrentDirectory());
        var configuredWorkspaceDirectory = configuration["Agent:WorkspaceDirectory"];
        var agentWorkspaceRoot = AgentWorkspaceRoot.Resolve(configuration);
        var agentWorkspaceDirectory = new LocalAgentWorkspaceDirectory(agentWorkspaceRoot);
        services.TryAddSingleton<IAgentWorkspaceDirectory>(agentWorkspaceDirectory);

        var exposureModeValue = toolsConfiguration.GetValue(
            "ExposureMode",
            ToolExposureMode.PermittedOnly.ToString());
        if (!Enum.TryParse<ToolExposureMode>(exposureModeValue, ignoreCase: true, out var toolExposureMode))
        {
            throw new InvalidOperationException(
                $"Runtime:Tools:ExposureMode must be '{ToolExposureMode.Always}', '{ToolExposureMode.PermittedOnly}' or '{ToolExposureMode.Deferred}'.");
        }

        services.AddLariAccessProfiles();
        services.TryAddSingleton<IAgentAccessPolicy, DefaultAgentAccessPolicy>();
        services.TryAddSingleton<Lari.AI.Core.Runs.Domain.RunChannelMarks>();

        var defaultLimits = RuntimeLimits.Default;
        services.TryAddSingleton(new RuntimeLimits(
            MaxIterations: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxIterations), defaultLimits.MaxIterations),
            MaxToolCalls: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxToolCalls), defaultLimits.MaxToolCalls),
            MaxDelegationDepth: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxDelegationDepth), defaultLimits.MaxDelegationDepth),
            MaxParallelToolCalls: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxParallelToolCalls), defaultLimits.MaxParallelToolCalls),
            MaxExecutionDuration: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxExecutionDuration), defaultLimits.MaxExecutionDuration),
            MaxIndividualToolDuration: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxIndividualToolDuration), defaultLimits.MaxIndividualToolDuration),
            MaxChildAgents: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxChildAgents), defaultLimits.MaxChildAgents),
            MaxAutoDelegationTargets: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxAutoDelegationTargets), defaultLimits.MaxAutoDelegationTargets),
            MaxContextCompactionRetries: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxContextCompactionRetries), defaultLimits.MaxContextCompactionRetries),
            MaxPausedTranscriptBytes: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxPausedTranscriptBytes), defaultLimits.MaxPausedTranscriptBytes),
            ModelStreamIdleTimeout: limitsConfiguration.GetValue(nameof(RuntimeLimits.ModelStreamIdleTimeout), defaultLimits.ModelStreamIdleTimeout),
            MaxActiveSkillsPerConversation: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxActiveSkillsPerConversation), defaultLimits.MaxActiveSkillsPerConversation),
            // Tree-wide limits: absent (the default) means no cap beyond the per-run counts above.
            MaxRootIterations: limitsConfiguration.GetValue<int?>(nameof(RuntimeLimits.MaxRootIterations), null),
            MaxRootToolCalls: limitsConfiguration.GetValue<int?>(nameof(RuntimeLimits.MaxRootToolCalls), null),
            MaxPaidToolCallsPerRun: limitsConfiguration.GetValue<int?>(nameof(RuntimeLimits.MaxPaidToolCallsPerRun), null),
                        MaxParallelDelegations: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxParallelDelegations), defaultLimits.MaxParallelDelegations))
        {
            MaxRunCostUsd = ReadRunCostCeiling(limitsConfiguration),
            FallbackOnRefusal = limitsConfiguration.GetValue(nameof(RuntimeLimits.FallbackOnRefusal), defaultLimits.FallbackOnRefusal),
            ModelCallRetries = limitsConfiguration.GetValue(nameof(RuntimeLimits.ModelCallRetries), defaultLimits.ModelCallRetries),
            ModelCallRetryDelay = limitsConfiguration.GetValue(nameof(RuntimeLimits.ModelCallRetryDelay), defaultLimits.ModelCallRetryDelay),
            OutputDeltaCoalesceInterval = limitsConfiguration.GetValue(nameof(RuntimeLimits.OutputDeltaCoalesceInterval), defaultLimits.OutputDeltaCoalesceInterval)
        });

        var globalStrategy = ReadStrategy(contextConfiguration, "Runtime:Context") ?? CompactionStrategy.Extractive;
        var globalSummarizationClient = ReadClientName(contextConfiguration);
        if (globalStrategy == CompactionStrategy.Summarized && globalSummarizationClient is null)
        {
            throw new InvalidOperationException(
                "Runtime:Context:SummarizationChatClientName is required when Runtime:Context:Strategy is 'Summarized'.");
        }

        var globalTriggerRatio = ReadTriggerRatio(contextConfiguration, "Runtime:Context") ?? 0.85d;
        var modelContextProfiles = contextConfiguration.GetSection("Models")
            .GetChildren()
            .ToDictionary(
                section => section.Key,
                section => new RuntimeModelContextOptions
                {
                    SupportsImages = section.GetValue<bool?>("SupportsImages"),
                    MaxInputTokens = section.GetValue<int?>("MaxInputTokens"),
                    ReservedOutputTokens = section.GetValue<int?>("ReservedOutputTokens"),
                    MaxHistoryTokens = section.GetValue<int?>("MaxHistoryTokens"),
                    MaxHistoryMessages = section.GetValue<int?>("MaxHistoryMessages"),
                    MaxSummaryTokens = section.GetValue<int?>("MaxSummaryTokens"),
                    MaxToolResponseCharacters = section.GetValue<int?>("MaxToolResponseCharacters"),
                    CharactersPerToken = section.GetValue<double?>("CharactersPerToken"),
                    CompactionTriggerRatio = ReadTriggerRatio(section, $"Runtime:Context:Models:{section.Key}"),
                    CompactionTargetRatio = ReadTargetRatio(
                        section,
                        $"Runtime:Context:Models:{section.Key}",
                        ReadTriggerRatio(section, $"Runtime:Context:Models:{section.Key}") ?? globalTriggerRatio),
                    Strategy = ReadModelStrategy(section, $"Runtime:Context:Models:{section.Key}", globalStrategy, globalSummarizationClient),
                    SummarizationChatClientName = ReadClientName(section)
                },
                StringComparer.OrdinalIgnoreCase);
        services.TryAddSingleton(new RuntimeContextOptions
        {
            MaxInputTokens = contextConfiguration.GetValue("MaxInputTokens", 0),
            DefaultTimeContext = contextConfiguration.GetValue("DefaultTimeContext", AgentTimeContext.None),
            UnknownModelContextTokens = contextConfiguration.GetValue("UnknownModelContextTokens", 32_000),
            SummarizeHistory = contextConfiguration.GetValue("SummarizeHistory", true),
            AttachmentContextRatio = contextConfiguration.GetValue("AttachmentContextRatio", 0.50d),
            MaxImagesPerRequest = contextConfiguration.GetValue("MaxImagesPerRequest", 8),
            MaxImageBytes = contextConfiguration.GetValue("MaxImageBytes", 5L * 1024 * 1024),
            HistorySummaryTriggerRatio = contextConfiguration.GetValue("HistorySummaryTriggerRatio", 0.80d),
            HistoryKeepRatio = contextConfiguration.GetValue("HistoryKeepRatio", 0.30d),
            HistorySummaryBackgroundRatio = contextConfiguration.GetValue("HistorySummaryBackgroundRatio", 0.65d),
            HistorySummaryTokens = contextConfiguration.GetValue("HistorySummaryTokens", 2_000),
            HistorySummaryTimeout = TimeSpan.FromSeconds(contextConfiguration.GetValue("HistorySummaryTimeoutSeconds", 120)),
            SectionedSummaries = contextConfiguration.GetValue("SectionedSummaries", false),
            UnifiedSummaries = contextConfiguration.GetValue("UnifiedSummaries", false),
            ReservedOutputTokens = contextConfiguration.GetValue("ReservedOutputTokens", 0),
            MaxHistoryTokens = contextConfiguration.GetValue("MaxHistoryTokens", 0),
            MaxHistoryMessages = contextConfiguration.GetValue("MaxHistoryMessages", 0),
            MaxSummaryTokens = contextConfiguration.GetValue("MaxSummaryTokens", 1_500),
            MaxSummaryPasses = contextConfiguration.GetValue("MaxSummaryPasses", 1),
            MaxToolResponseCharacters = contextConfiguration.GetValue("MaxToolResponseCharacters", 16_000),
            ToolExposureMode = toolExposureMode,
            DeferredToolsMinimum = toolsConfiguration.GetValue("DeferredToolsMinimum", 10),
            DefaultCharactersPerToken = contextConfiguration.GetValue("DefaultCharactersPerToken", 4d),
            CalibrateFromUsage = contextConfiguration.GetValue("CalibrateFromUsage", false),
            CompactionTriggerRatio = globalTriggerRatio,
            CompactionTargetRatio = ReadTargetRatio(contextConfiguration, "Runtime:Context", globalTriggerRatio) ?? 0.60d,
            Strategy = globalStrategy,
            SummarizationChatClientName = globalSummarizationClient,
            ServerCompactionTriggerTokens = contextConfiguration.GetValue<int?>("ServerCompactionTriggerTokens"),
            ModelProfiles = modelContextProfiles
        });

        var toolRetention = new RuntimeToolRetentionOptions(
            TimeSpan.FromHours(Math.Max(1d, toolsConfiguration.GetValue("UploadRetentionHours", 24d))),
            TimeSpan.FromHours(Math.Max(1d, toolsConfiguration.GetValue("OutputRetentionHours", 24d))));
        services.TryAddSingleton(toolRetention);
        var imageAnalysisConfiguration = toolsConfiguration.GetSection("ImageAnalysis");
        var imageAnalysisDefaults = new Lari.AI.Runtime.Tools.BuiltIn.ImageAnalysisToolOptions();
        services.TryAddSingleton(new Lari.AI.Runtime.Tools.BuiltIn.ImageAnalysisToolOptions
        {
            MaxImagesPerCall = imageAnalysisConfiguration.GetValue("MaxImagesPerCall", imageAnalysisDefaults.MaxImagesPerCall),
            MaxImageBytes = imageAnalysisConfiguration.GetValue("MaxImageBytes", imageAnalysisDefaults.MaxImageBytes),
            MaxTotalBytes = imageAnalysisConfiguration.GetValue("MaxTotalBytes", imageAnalysisDefaults.MaxTotalBytes),
            MaxOutputTokens = imageAnalysisConfiguration.GetValue<int?>("MaxOutputTokens", imageAnalysisDefaults.MaxOutputTokens),
            AllowedContentTypes = imageAnalysisConfiguration.GetSection("AllowedContentTypes").Get<string[]>() ?? imageAnalysisDefaults.AllowedContentTypes
        }.Normalized());
        services.TryAddSingleton<DefaultToolOutputMaterializer>(provider =>
            new DefaultToolOutputMaterializer(
                provider.GetRequiredService<IAgentWorkspaceDirectory>().RootDirectory,
                toolRetention.OutputRetention,
                logger: provider.GetRequiredService<ILogger<DefaultToolOutputMaterializer>>(),
                workspaceDirectory: provider.GetRequiredService<IAgentWorkspaceDirectory>()));
        services.TryAddSingleton<IToolOutputMaterializer>(provider =>
            provider.GetRequiredService<DefaultToolOutputMaterializer>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, ToolOutputCleanupService>());
        services.TryAddSingleton<IAgentFileStore>(provider =>
            new LocalAgentFileStore(
                provider.GetRequiredService<IAgentWorkspaceDirectory>().RootDirectory,
                toolRetention.UploadRetention,
                logger: provider.GetRequiredService<ILogger<LocalAgentFileStore>>(),
                workspaceDirectory: provider.GetRequiredService<IAgentWorkspaceDirectory>()));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, AgentFileCleanupService>());
        // A chat message longer than Lari:Chat:InlineInputCharacters is saved as a file instead of filling the model context.
        var chatInputOptions = ChatInputOptions.FromConfiguration(configuration);
        services.TryAddSingleton(chatInputOptions);
        // The counters of the caps: this process's by default; a host with a durable provider registers the shared store first or after
        // (AddLariApiLargeInputQuota chooses with Lari:Chat:QuotaStore).
        services.TryAddSingleton<ILargeInputQuotaStore>(provider =>
            new LocalLargeInputQuotaStore(provider.GetRequiredService<IAgentWorkspaceDirectory>()));
        services.TryAddSingleton<ILargeInputStore>(provider =>
            new LocalLargeInputStore(
                provider.GetRequiredService<IAgentWorkspaceDirectory>(),
                chatInputOptions,
                logger: provider.GetService<ILogger<LocalLargeInputStore>>(),
                quota: provider.GetRequiredService<ILargeInputQuotaStore>()));
        services.TryAddSingleton<LargeInputIntake>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, LargeInputCleanupService>());
        // The artifact records expire with the files they describe.
        services.TryAddSingleton(new Lari.AI.Runtime.Runs.Application.RunArtifactCleanupOptions(toolRetention.UploadRetention));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, Lari.AI.Runtime.Runs.Application.RunArtifactCleanupService>());
        var stepStoreCleanup = RunStepStoreCleanupOptions.FromConfiguration(configuration);
        services.TryAddSingleton(stepStoreCleanup);
        var historyRetention = RunHistoryRetentionOptions.FromConfiguration(configuration);
        services.TryAddSingleton(historyRetention);
        // Deleting a conversation removes the run steps, checkpoints, artifact records, events and runs of that conversation.
        services.TryAddSingleton<Lari.AI.Runtime.Runs.Application.RunSessionCleanup>();
        services.TryAddSingleton<Lari.AI.Core.Privacy.IDataSubjectEraser, Lari.AI.Runtime.Privacy.DataSubjectEraser>();
        services.TryAddSingleton<Lari.AI.Runtime.Runs.Application.ConversationRetention>();
        if (historyRetention.Enabled)
        {
            // On by default (180 days): conversations, finished runs and run events hold the conversation text and tool results.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, RunHistoryRetentionService>());
        }
        services.TryAddSingleton(BillingOptions.FromConfiguration(configuration));
        // Model-call spans and metrics: one instance, so provider and model label caps hold across the runtime, the usage recorder and the generation clients.
        var modelTelemetryOptions = Lari.AI.Runtime.Observability.Application.ModelCallTelemetryOptions.FromConfiguration(configuration);
        Lari.AI.Core.Observability.Domain.TenantHash.UseSalt(modelTelemetryOptions.TenantHashSalt);
        Lari.AI.Core.Observability.Domain.UserHash.UseKey(modelTelemetryOptions.UserHashKey);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, Lari.AI.Runtime.Observability.Application.UserHashKeyStartupCheck>());
        // The run gauges count the run store (cached for 15 s); created at host start so the instruments exist before the first scrape.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, Lari.AI.Runtime.Observability.Application.RunActivityMetrics>(provider =>
                new Lari.AI.Runtime.Observability.Application.RunActivityMetrics(provider.GetRequiredService<IServiceScopeFactory>())));
        services.TryAddSingleton(modelTelemetryOptions);
        services.TryAddSingleton(provider => new Lari.AI.Runtime.Observability.Application.ModelCallTelemetry(
            provider.GetRequiredService<Lari.AI.Runtime.Observability.Application.ModelCallTelemetryOptions>(),
            provider.GetService<Lari.AI.Core.Observability.Ports.IModelCallContentScrubber>()));
        services.TryAddSingleton(HookAuthoringOptions.FromConfiguration(configuration));
        if (stepStoreCleanup.Enabled)
        {
            // Off by default: the rows are the replay record of a step, so the host decides to start expiring them.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, RunStepStoreCleanupService>());
        }

        services.TryAddSingleton<IToolExposurePolicy, DefaultToolExposurePolicy>();

        // The automatic DefaultAgent provider: needs the module registry and enablement store, which a library host without a
        // module system does not have; the factory then yields no resolver and the DefaultAgent keeps its own provider.
        services.TryAddSingleton<IDefaultAgentProviderResolver>(provider =>
        {
            var modules = provider.GetService<Lari.AI.Core.Modules.Ports.IModuleRegistry>();
            var enablement = provider.GetService<Lari.AI.Core.Modules.Ports.IModuleEnablementStore>();
            return modules is null || enablement is null
                ? null!
                : new DefaultAgentProviderResolver(
                    modules,
                    enablement,
                    provider.GetServices<IChatClientFactory>(),
                    DefaultAgentProviderOptions.FromConfiguration(provider.GetService<IConfiguration>()),
                    provider.GetService<Lari.AI.Core.Modules.Ports.IModuleConfigStore>(),
                    provider.GetService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>(),
                    provider.GetService<IConfiguration>(),
                    logger: provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()
                        ?.CreateLogger<DefaultAgentProviderResolver>());
        });

        var userQuestionsConfiguration = configuration.GetSection("Lari:UserQuestions");
        var defaultUserQuestions = new UserQuestionOptions();
        services.TryAddSingleton(new UserQuestionOptions
        {
            Enabled = userQuestionsConfiguration.GetValue("Enabled", defaultUserQuestions.Enabled),
            MaxPerRun = userQuestionsConfiguration.GetValue("MaxPerRun", defaultUserQuestions.MaxPerRun),
            TimeoutMinutes = userQuestionsConfiguration.GetValue("TimeoutMinutes", defaultUserQuestions.TimeoutMinutes)
        });
        var toolApprovalsConfiguration = configuration.GetSection("Lari:ToolApprovals");
        services.TryAddSingleton(new ToolApprovalOptions
        {
            TimeoutMinutes = toolApprovalsConfiguration.GetValue("TimeoutMinutes", new ToolApprovalOptions().TimeoutMinutes),
            SecondPersonTenants = toolApprovalsConfiguration.GetSection("SecondPersonTenants").GetChildren()
                .Select(child => child.Value?.Trim()).OfType<string>().Where(value => value.Length > 0).ToArray(),
            BackupApprovers = toolApprovalsConfiguration.GetSection("BackupApprovers").GetChildren()
                .Where(child => !string.IsNullOrWhiteSpace(child.Value))
                .ToDictionary(child => child.Key, child => child.Value!.Trim(), StringComparer.OrdinalIgnoreCase)
        });
        // On SIGTERM: refuses new runs, lets the running ones finish for a configurable time, then cancels what is left.
        services.TryAddSingleton(new Lari.AI.Runtime.Runs.Application.RunDrainOptions
        {
            ShutdownDrainSeconds = Math.Max(0, configuration.GetValue(
                "Lari:Runs:ShutdownDrainSeconds", new Lari.AI.Runtime.Runs.Application.RunDrainOptions().ShutdownDrainSeconds))
        });
        services.TryAddSingleton<Lari.AI.Runtime.Runs.Application.RunDrainTracker>();
        // Built by a factory: only a host starts hosted services, so a container without a host (a console program) still validates.
        services.AddHostedService(provider => ActivatorUtilities.CreateInstance<Lari.AI.Runtime.Runs.Application.RunDrainService>(provider));
        // Ends the runs whose tool approval nobody decided in time.
        services.AddHostedService(provider => new Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService(
            provider.GetRequiredService<IRunStore>(),
            provider,
            provider.GetRequiredService<ToolApprovalOptions>(),
            provider.GetRequiredService<ILogger<Lari.AI.Runtime.Runs.Application.ToolApprovalExpiryService>>(),
            provider.GetService<TimeProvider>()));
        // Expires the questions nobody answered in time; it does nothing with a run store that cannot record questions.
        services.AddHostedService(provider => new Lari.AI.Runtime.Runs.Application.UserQuestionExpiryService(
            provider.GetRequiredService<IRunStore>(),
            provider,
            provider.GetRequiredService<ILogger<Lari.AI.Runtime.Runs.Application.UserQuestionExpiryService>>(),
            provider.GetService<TimeProvider>()));

        services.TryAddSingleton<IAgentRuntime>(provider =>
            new InMemoryAgentRuntime(
                promptCatalog: provider.GetService<Lari.AI.Core.Prompts.Ports.IPromptCatalog>(),
                userQuestionOptions: provider.GetRequiredService<UserQuestionOptions>(),
                toolApprovalOptions: provider.GetRequiredService<ToolApprovalOptions>(),
                agentRegistry: provider.GetRequiredService<IAgentRegistry>(),
                chatClientProvider: provider.GetRequiredService<IChatClientProvider>(),
                runStore: provider.GetRequiredService<IRunStore>(),
                runEventBus: provider.GetRequiredService<IRunEventBus>(),
                runtimeLimits: provider.GetRequiredService<RuntimeLimits>(),
                runStepIdempotencyStore: provider.GetService<IRunStepIdempotencyStore>(),
                placeholderRegistry: provider.GetService<IPlaceholderRegistry>(),
                toolRegistry: provider.GetRequiredService<IToolRegistry>(),
                toolInvoker: provider.GetRequiredService<IToolInvoker>(),
                sessionStore: provider.GetRequiredService<IChatSessionStore>(),
                messageStore: provider.GetRequiredService<IChatMessageStore>(),
                authorizationService: provider.GetRequiredService<ILariAuthorizationService>(),
                pricingService: provider.GetService<IPricingService>(),
                costCalculator: provider.GetService<ICostCalculator>(),
                budgetService: provider.GetService<IBudgetService>(),
                runSpendGate: provider.GetService<IRunSpendGate>(),
                userAccess: provider.GetService<Lari.AI.Core.Identity.Ports.IUserAccessStore>(),
                userQuestionGuards: provider.GetServices<Lari.AI.Core.Runs.Ports.IUserQuestionGuard>(),
                approvalChangeSources: provider.GetServices<Lari.AI.Core.Tools.Ports.IApprovalChangeSource>(),
                approvalPreviewSources: provider.GetServices<Lari.AI.Core.Tools.Ports.IApprovalPreviewSource>(),
                hookService: provider.GetService<IHookService>(),
                placeholderSubstitutionService: provider.GetService<IPlaceholderTextSubstitutionService>(),
                memoryContextInjector: provider.GetService<IMemoryContextInjector>(),
                ledgerWriter: provider.GetService<IUsageLedgerWriter>(),
                logger: provider.GetService<ILogger<InMemoryAgentRuntime>>(),
                runEventStore: provider.GetService<IAgentRunEventStore>(),
                sequenceAllocator: provider.GetService<IRunEventSequenceAllocator>(),
                noticeLocalizer: provider.GetService<IRuntimeNoticeLocalizer>(),
                userPreferences: provider.GetService<Lari.AI.Core.Identity.Ports.IUserPreferencesStore>(),
                contextOptions: provider.GetRequiredService<RuntimeContextOptions>(),
                toolExposurePolicy: provider.GetRequiredService<IToolExposurePolicy>(),
                toolOutputMaterializer: provider.GetRequiredService<IToolOutputMaterializer>(),
                agentTopologyResolver: provider.GetRequiredService<IAgentTopologyResolver>(),
                skillCatalog: provider.GetRequiredService<ISkillCatalog>(),
                skillActivationStore: provider.GetRequiredService<ISkillActivationStore>(),
                executionBackends: provider.GetServices<IAgentExecutionBackend>(),
                modelCallUsageRecorder: provider.GetService<IModelCallUsageRecorder>(),
                userMediaContent: provider.GetService<Lari.AI.Core.UserMedia.Ports.IUserMediaContentReader>(),
                systemSettings: provider.GetService<Lari.AI.Core.Identity.Ports.ISystemSettingsStore>(),
                imageAnalysis: provider.GetService<Lari.AI.Core.UserMedia.Ports.IImageAnalysisService>(),
                modelAvailability: provider.GetService<Lari.AI.Core.Providers.Ports.IModelAvailabilityService>(),
                agentFileStore: provider.GetService<Lari.AI.Runtime.Agents.Files.IAgentFileStore>(),
                continuationDispatcher: provider.GetService<IRunContinuationDispatcher>(),
                toolCallPipeline: provider.GetService<IToolCallPipeline>(),
                billingOptions: provider.GetService<BillingOptions>(),
                cliApprovalStore: provider.GetService<Lari.AI.Core.Agents.Ports.ICliApprovalStore>(),
                maxCliApprovalPauses: provider.GetService<Lari.AI.Runtime.Agents.Execution.Cli.CliAgentOptions>()?.MaxApprovalPausesPerRun ?? 5,
                artifactStore: provider.GetService<IRunArtifactStore>(),
                runOwnerships: provider.GetService<RunOwnershipRegistry>(),
                delegationInputFormatter: provider.GetService<Lari.AI.Core.Agents.Ports.IDelegationInputFormatter>(),
                backgroundActions: provider.GetService<Lari.AI.Runtime.BackgroundActions.IBackgroundActionService>(),
                largeInputStore: provider.GetService<ILargeInputStore>(),
                modelTelemetry: provider.GetRequiredService<Lari.AI.Runtime.Observability.Application.ModelCallTelemetry>(),
                defaultAgentProviderResolver: provider.GetService<IDefaultAgentProviderResolver>(),
                webhookPublisher: provider.GetService<Lari.AI.Runtime.Webhooks.RunWebhookPublisher>(),
                guardrails: provider.GetService<Lari.AI.Core.Guardrails.Ports.IGuardrailEvaluator>(),
                runChannels: provider.GetService<Lari.AI.Core.Runs.Domain.RunChannelMarks>(),
                outcomeEvaluator: provider.GetService<Lari.AI.Core.Agents.Ports.IOutcomeEvaluator>(),
                workPlans: provider.GetService<Lari.AI.Core.Plans.Ports.IWorkPlanStore>(),
                ragCatalog: provider.GetService<Lari.AI.Core.Retrieval.Ports.IRagCatalogStore>(),
                turnFactsProviders: provider.GetServices<Lari.AI.Core.Conversations.Ports.ITurnFactsProvider>()));

        // Background (detached) tool actions: store, service, executor. A durable store registered by the host wins over the in-memory one.
        Lari.AI.Runtime.BackgroundActions.BackgroundActionServiceExtensions.AddLariBackgroundActions(services, configuration);

        // The decision of a tool approval is a run event (ApprovalDecided), numbered from the same allocator as the run's other events.
        services.TryAddSingleton(provider => new Lari.AI.Runtime.Runs.Application.ApprovalDecisionNotifier(
            provider.GetRequiredService<IRunEventBus>(),
            provider.GetService<IAgentRunEventStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<Lari.AI.Runtime.Runs.Application.ApprovalDecisionNotifier>>(),
            sequenceAllocator: provider.GetService<IRunEventSequenceAllocator>(),
            runStore: provider.GetService<IRunStore>()));

        // Approving by a channel reply: the stores a durable adapter replaces, and the decision path shared with the console.
        services.TryAddSingleton<Lari.AI.Core.ChannelApprovals.IChannelApprovalPromptStore, Lari.AI.Runtime.ChannelApprovals.InMemoryChannelApprovalPromptStore>();
        services.TryAddSingleton<Lari.AI.Core.ChannelApprovals.IChannelSenderLinkStore, Lari.AI.Runtime.ChannelApprovals.InMemoryChannelSenderLinkStore>();
        services.TryAddSingleton<IDecidedRunResumer>(provider => new Lari.AI.Runtime.Runs.Application.OrchestratorDecidedRunResumer(
            provider.GetRequiredService<Lari.AI.Runtime.Runs.Orchestration.IAgentRunOrchestrator>(),
            provider.GetService<Lari.AI.Runtime.Runs.Application.RunDrainTracker>(),
            provider.GetService<ILogger<Lari.AI.Runtime.Runs.Application.OrchestratorDecidedRunResumer>>()));
        // Transient: the observers come from the channel modules, which may depend on this service.
        services.TryAddTransient<IToolDecisionService>(provider => new Lari.AI.Runtime.Runs.Application.ToolDecisionService(
            provider.GetRequiredService<IAgentRuntime>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IDecidedRunResumer>(),
            provider.GetService<IToolRegistry>(),
            provider.GetService<Lari.AI.Core.Identity.Ports.ISecurityAuditStore>(),
            provider.GetService<Lari.AI.Runtime.Runs.Application.ApprovalDecisionNotifier>(),
            provider.GetServices<IToolDecisionObserver>(),
            provider.GetService<ILogger<Lari.AI.Runtime.Runs.Application.ToolDecisionService>>(),
            accessChecks: provider.GetServices<Lari.AI.Core.Tools.Ports.IApprovalAccessCheck>()));

        // Read-only run media references depend only on IRunStore, so every host (in-memory or durable) gets them.
        services.TryAddSingleton<Lari.AI.Core.UserMedia.Ports.IRunMediaReferences, RunStoreMediaReferences>();

        // The vision call behind analyze_image and the automatic description of attached images.
        services.TryAddSingleton<Lari.AI.Core.UserMedia.Ports.IImageAnalysisService>(provider => new Lari.AI.Runtime.UserMedia.Application.ImageAnalysisService(
            provider.GetRequiredService<IChatClientProvider>(),
            provider.GetService<Lari.AI.Core.Identity.Ports.ISystemSettingsStore>(),
            provider.GetService<IPricingService>(),
            provider.GetService<ICostCalculator>(),
            provider.GetService<RuntimeContextOptions>(),
            provider.GetService<ILogger<Lari.AI.Runtime.UserMedia.Application.ImageAnalysisService>>(),
            provider.GetService<IModelCallUsageRecorder>(),
            provider.GetService<Lari.AI.Runtime.Observability.Application.ModelCallTelemetry>()?.Labels,
            provider.GetService<Lari.AI.Runtime.Tools.BuiltIn.ImageAnalysisToolOptions>()));

        // Reads the document images the local OCR engine read poorly; only asked when a host composes an OCR engine.
        services.TryAddSingleton<Lari.AI.Core.Documents.Ports.IOcrFallbackService>(provider => new Lari.AI.Runtime.UserMedia.Application.VisionOcrFallbackService(
            provider.GetRequiredService<Lari.AI.Core.UserMedia.Ports.IImageAnalysisService>(),
            provider.GetService<IConfiguration>()?["DefaultAgent:ChatClientName"],
            provider.GetService<IConfiguration>()?["DefaultAgent:ModelId"],
            provider.GetService<ILogger<Lari.AI.Runtime.UserMedia.Application.VisionOcrFallbackService>>()));

        services.TryAddSingleton<Lari.AI.Core.Providers.Ports.IModelAvailabilityService>(provider =>
            new Lari.AI.Runtime.Providers.Application.ModelAvailabilityService(provider.GetRequiredService<IChatClientProvider>()));

        return services;
    }

    private static CompactionStrategy? ReadStrategy(IConfiguration section, string path)
    {
        var value = section["Strategy"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        foreach (var name in Enum.GetNames<CompactionStrategy>())
        {
            if (string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return Enum.Parse<CompactionStrategy>(name);
            }
        }

        throw new InvalidOperationException(
            $"{path}:Strategy must be {string.Join(" or ", Enum.GetNames<CompactionStrategy>().Select(name => $"'{name}'"))}.");
    }

    private static CompactionStrategy? ReadModelStrategy(
        IConfiguration section,
        string path,
        CompactionStrategy globalStrategy,
        string? globalClient)
    {
        var strategy = ReadStrategy(section, path);
        if ((strategy ?? globalStrategy) == CompactionStrategy.Summarized
            && ReadClientName(section) is null
            && globalClient is null)
        {
            throw new InvalidOperationException(
                $"{path}:SummarizationChatClientName is required when {path}:Strategy is 'Summarized'.");
        }

        return strategy;
    }

    // "none" turns the ceiling off; an absent or empty value keeps the default.
    private static decimal? ReadRunCostCeiling(IConfiguration limits)
        => string.Equals(limits[nameof(RuntimeLimits.MaxRunCostUsd)]?.Trim(), "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : limits.GetValue<decimal?>(nameof(RuntimeLimits.MaxRunCostUsd), null) ?? RuntimeLimits.DefaultMaxRunCostUsd;

    private static string? ReadClientName(IConfiguration section)
    {
        var value = section["SummarizationChatClientName"];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static double? ReadTriggerRatio(IConfiguration section, string path)
    {
        var value = section["CompactionTriggerRatio"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ratio)
            || ratio is not > 0d or > 1d)
        {
            throw new InvalidOperationException(
                $"{path}:CompactionTriggerRatio must be a number greater than 0 and at most 1.");
        }

        return ratio;
    }

    private static double? ReadTargetRatio(IConfiguration section, string path, double triggerRatio)
    {
        var value = section["CompactionTargetRatio"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ratio)
            || ratio < 0.1d
            || ratio >= triggerRatio)
        {
            throw new InvalidOperationException(
                $"{path}:CompactionTargetRatio must be a number greater than 0 and less than CompactionTriggerRatio.");
        }

        return ratio;
    }
}
