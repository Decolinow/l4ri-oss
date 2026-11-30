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
                $"Runtime:Tools:ExposureMode must be '{ToolExposureMode.Always}' or '{ToolExposureMode.PermittedOnly}'.");
        }

        services.AddLariAccessProfiles();
        services.TryAddSingleton<IAgentAccessPolicy, DefaultAgentAccessPolicy>();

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
            MaxActiveSkillsPerConversation: limitsConfiguration.GetValue(nameof(RuntimeLimits.MaxActiveSkillsPerConversation), defaultLimits.MaxActiveSkillsPerConversation)));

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
            MaxInputTokens = contextConfiguration.GetValue("MaxInputTokens", 12_000),
            ReservedOutputTokens = contextConfiguration.GetValue("ReservedOutputTokens", 2_000),
            MaxHistoryTokens = contextConfiguration.GetValue("MaxHistoryTokens", 6_000),
            MaxHistoryMessages = contextConfiguration.GetValue("MaxHistoryMessages", 50),
            MaxSummaryTokens = contextConfiguration.GetValue("MaxSummaryTokens", 600),
            MaxToolResponseCharacters = contextConfiguration.GetValue("MaxToolResponseCharacters", 16_000),
            ToolExposureMode = toolExposureMode,
            DefaultCharactersPerToken = contextConfiguration.GetValue("DefaultCharactersPerToken", 4d),
            CompactionTriggerRatio = globalTriggerRatio,
            CompactionTargetRatio = ReadTargetRatio(contextConfiguration, "Runtime:Context", globalTriggerRatio) ?? 0.60d,
            Strategy = globalStrategy,
            SummarizationChatClientName = globalSummarizationClient,
            ModelProfiles = modelContextProfiles
        });

        var toolRetention = new RuntimeToolRetentionOptions(
            TimeSpan.FromHours(Math.Max(1d, toolsConfiguration.GetValue("UploadRetentionHours", 24d))),
            TimeSpan.FromHours(Math.Max(1d, toolsConfiguration.GetValue("OutputRetentionHours", 24d))));
        services.TryAddSingleton(toolRetention);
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

        services.TryAddSingleton<IAgentRuntime>(provider =>
            new InMemoryAgentRuntime(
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
                hookService: provider.GetService<IHookService>(),
                placeholderSubstitutionService: provider.GetService<IPlaceholderTextSubstitutionService>(),
                memoryContextInjector: provider.GetService<IMemoryContextInjector>(),
                ledgerWriter: provider.GetService<IUsageLedgerWriter>(),
                logger: provider.GetService<ILogger<InMemoryAgentRuntime>>(),
                runEventStore: provider.GetService<IAgentRunEventStore>(),
                sequenceAllocator: provider.GetService<IRunEventSequenceAllocator>(),
                contextOptions: provider.GetRequiredService<RuntimeContextOptions>(),
                toolExposurePolicy: provider.GetRequiredService<IToolExposurePolicy>(),
                toolOutputMaterializer: provider.GetRequiredService<IToolOutputMaterializer>(),
                agentTopologyResolver: provider.GetRequiredService<IAgentTopologyResolver>(),
                skillCatalog: provider.GetRequiredService<ISkillCatalog>(),
                skillActivationStore: provider.GetRequiredService<ISkillActivationStore>(),
                executionBackends: provider.GetServices<IAgentExecutionBackend>(),
                modelCallUsageRecorder: provider.GetService<IModelCallUsageRecorder>(),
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
                defaultAgentProviderResolver: provider.GetService<IDefaultAgentProviderResolver>()));

        // Background (detached) tool actions: store, service, executor. A durable store registered by the host wins over the in-memory one.
        Lari.AI.Runtime.BackgroundActions.BackgroundActionServiceExtensions.AddLariBackgroundActions(services, configuration);

        // The decision of a tool approval is a run event (ApprovalDecided), numbered from the same allocator as the run's other events.
        services.TryAddSingleton(provider => new Lari.AI.Runtime.Runs.Application.ApprovalDecisionNotifier(
            provider.GetRequiredService<IRunEventBus>(),
            provider.GetService<IAgentRunEventStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ILogger<Lari.AI.Runtime.Runs.Application.ApprovalDecisionNotifier>>(),
            sequenceAllocator: provider.GetService<IRunEventSequenceAllocator>()));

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
            $"{path}:Strategy must be '{nameof(CompactionStrategy.Extractive)}' or '{nameof(CompactionStrategy.Summarized)}'.");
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
