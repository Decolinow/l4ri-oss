using Lari.AI.Core.Agents.Ports;
using System.ComponentModel;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Tools.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class AgentExecutionRuntimeServiceExtensionsTests
{
    [Fact]
    public void ReadsHostConfigurationAndRegistersAgentExecutionDefaults()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "l4ri-runtime-agent-host");
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Agent:WorkingDirectory"] = workingDirectory,
            ["Agent:WorkspaceDirectory"] = "private-workspace",
            ["Runtime:Context:MaxInputTokens"] = "8192",
            ["Runtime:Context:ReservedOutputTokens"] = "1024",
            ["Runtime:Context:Models:openai/gpt-4o:MaxInputTokens"] = "4096",
            ["Runtime:Context:Models:openai/gpt-4o:CharactersPerToken"] = "3.5",
            ["Runtime:Tools:ExposureMode"] = "Always",
            ["Runtime:Tools:OutputRetentionHours"] = "6",
            ["Runtime:Tools:UploadRetentionHours"] = "12"
        });
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddLariAgentExecutionRuntime(configuration);

        using var provider = services.BuildServiceProvider();
        var context = provider.GetRequiredService<RuntimeContextOptions>();
        var workspace = provider.GetRequiredService<IAgentWorkspaceDirectory>();

        Assert.Equal(8192, context.MaxInputTokens);
        Assert.Equal(1024, context.ReservedOutputTokens);
        Assert.Equal(ToolExposureMode.Always, context.ToolExposureMode);
        Assert.Equal(4096, context.ModelProfiles["openai/gpt-4o"].MaxInputTokens);
        Assert.Equal(3.5, context.ModelProfiles["openai/gpt-4o"].CharactersPerToken);
        Assert.Equal(Path.GetFullPath(Path.Combine(workingDirectory, "private-workspace")), workspace.RootDirectory);
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(IAgentRuntime)
            && descriptor.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAgentAccessPolicy));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAgentFileStore));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IToolOutputMaterializer));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IToolExposurePolicy));
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(AgentFileCleanupService));
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(ToolOutputCleanupService));
    }

    [Fact]
    public void BindsCommandHookTenantsAndDefaultsToNoTenant()
    {
        var empty = new ServiceCollection();
        empty.AddLogging();
        empty.AddLariAgentExecutionRuntime(CreateConfiguration());
        using var emptyProvider = empty.BuildServiceProvider();
        Assert.Empty(emptyProvider.GetRequiredService<Lari.AI.Runtime.Agents.Execution.HookAuthoringOptions>().CommandHookTenants);
        Assert.False(emptyProvider.GetRequiredService<Lari.AI.Runtime.Agents.Execution.HookAuthoringOptions>()
            .AllowsCommandHooks("acme"));

        var configured = new ServiceCollection();
        configured.AddLogging();
        configured.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Hooks:CommandHookTenants:0"] = "acme",
            ["Runtime:Hooks:CommandHookTenants:1"] = " Beta "
        }));
        using var configuredProvider = configured.BuildServiceProvider();
        var options = configuredProvider.GetRequiredService<Lari.AI.Runtime.Agents.Execution.HookAuthoringOptions>();
        Assert.True(options.AllowsCommandHooks("ACME"));
        Assert.True(options.AllowsCommandHooks("beta"));
        Assert.False(options.AllowsCommandHooks("other"));
        Assert.False(options.AllowsCommandHooks(""));
    }

    [Fact]
    public void PreservesHostOverridesAndIsIdempotent()
    {
        var customWorkspace = Mock.Of<IAgentWorkspaceDirectory>();
        var customRuntime = Mock.Of<IAgentRuntime>();
        var customAccessPolicy = Mock.Of<IAgentAccessPolicy>();
        var customContext = new RuntimeContextOptions { MaxInputTokens = 2048 };
        var services = new ServiceCollection();
        services.AddSingleton(customWorkspace);
        services.AddSingleton(customRuntime);
        services.AddSingleton(customAccessPolicy);
        services.AddSingleton(customContext);
        var configuration = CreateConfiguration();

        services.AddLariAgentExecutionRuntime(configuration);
        services.AddLariAgentExecutionRuntime(configuration);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAgentWorkspaceDirectory));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAgentRuntime));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAgentAccessPolicy));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(RuntimeContextOptions));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(AgentFileCleanupService));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(ToolOutputCleanupService));

        using var provider = services.BuildServiceProvider();
        Assert.Same(customWorkspace, provider.GetRequiredService<IAgentWorkspaceDirectory>());
        Assert.Same(customRuntime, provider.GetRequiredService<IAgentRuntime>());
        Assert.Same(customAccessPolicy, provider.GetRequiredService<IAgentAccessPolicy>());
        Assert.Same(customContext, provider.GetRequiredService<RuntimeContextOptions>());
    }

    [Fact]
    public void BindsCompactionSettingsFromRuntimeContext()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Context:Strategy"] = "summarized",
            ["Runtime:Context:SummarizationChatClientName"] = "summaries",
            ["Runtime:Context:CompactionTriggerRatio"] = "0.6",
            ["Runtime:Context:Models:openai/gpt-4o:Strategy"] = "Extractive",
            ["Runtime:Context:Models:openai/gpt-4o:CompactionTriggerRatio"] = "0.5"
        });
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddLariAgentExecutionRuntime(configuration);

        using var provider = services.BuildServiceProvider();
        var context = provider.GetRequiredService<RuntimeContextOptions>();
        Assert.Equal(CompactionStrategy.Summarized, context.Strategy);
        Assert.Equal("summaries", context.SummarizationChatClientName);
        Assert.Equal(0.6, context.CompactionTriggerRatio);
        var global = context.Resolve(null);
        Assert.Equal(CompactionStrategy.Summarized, global.Strategy);
        Assert.Equal("summaries", global.SummarizationChatClientName);
        Assert.Equal(0.6, global.CompactionTriggerRatio);
        var model = context.Resolve(new Microsoft.Extensions.AI.ChatClientMetadata(
            "openai", new Uri("https://example.invalid"), "gpt-4o"));
        Assert.Equal(CompactionStrategy.Extractive, model.Strategy);
        Assert.Equal(0.5, model.CompactionTriggerRatio);
    }

    [Fact]
    public void CompactionSettingsDefaultWhenAbsent()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddLariAgentExecutionRuntime(CreateConfiguration());

        using var provider = services.BuildServiceProvider();
        var budget = provider.GetRequiredService<RuntimeContextOptions>().Resolve(null);
        Assert.Equal(CompactionStrategy.Extractive, budget.Strategy);
        Assert.Null(budget.SummarizationChatClientName);
        Assert.Equal(0.85, budget.CompactionTriggerRatio);
    }

    [Theory]
    [InlineData("Runtime:Context:Strategy", "Foo", "Runtime:Context:Strategy")]
    [InlineData("Runtime:Context:Strategy", "Summarized", "SummarizationChatClientName")]
    [InlineData("Runtime:Context:CompactionTriggerRatio", "1.5", "CompactionTriggerRatio")]
    [InlineData("Runtime:Context:CompactionTriggerRatio", "0", "CompactionTriggerRatio")]
    [InlineData("Runtime:Context:CompactionTriggerRatio", "abc", "CompactionTriggerRatio")]
    [InlineData("Runtime:Context:Models:m:Strategy", "Summarized", "Runtime:Context:Models:m")]
    [InlineData("Runtime:Context:Models:m:Strategy", "1", "Runtime:Context:Models:m:Strategy")]
    public void RejectsInvalidCompactionSettingsAtRegistration(string key, string value, string expectedInMessage)
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?> { [key] = value });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariAgentExecutionRuntime(configuration));

        Assert.Contains(expectedInMessage, exception.Message);
    }

    [Fact]
    public void RejectsUnsupportedToolExposureModeDuringComposition()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Tools:ExposureMode"] = "Unrestricted"
        });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariAgentExecutionRuntime(configuration));

        Assert.Contains("Runtime:Tools:ExposureMode", exception.Message);
    }

    [Fact]
    public void BindsRuntimeLimitsFromConfiguration()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Limits:MaxIterations"] = "3",
            ["Runtime:Limits:MaxExecutionDuration"] = "00:00:30",
            ["Runtime:Limits:ModelStreamIdleTimeout"] = "00:00:45"
        });
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddLariAgentExecutionRuntime(configuration);

        using var provider = services.BuildServiceProvider();
        var limits = provider.GetRequiredService<RuntimeLimits>();
        Assert.Equal(3, limits.MaxIterations);
        Assert.Equal(TimeSpan.FromSeconds(30), limits.MaxExecutionDuration);
        Assert.Equal(RuntimeLimits.Default.MaxToolCalls, limits.MaxToolCalls);
        Assert.Equal(RuntimeLimits.Default.MaxIndividualToolDuration, limits.MaxIndividualToolDuration);
        Assert.Equal(TimeSpan.FromSeconds(45), limits.ModelStreamIdleTimeout);
    }

    [Fact]
    public void BindsTheConfiguredToolCallAndTreeWideLimits_AndLeavesTheTreeWideOnesOffByDefault()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Limits:MaxIterations"] = "16",
            ["Runtime:Limits:MaxToolCalls"] = "32",
            ["Runtime:Limits:MaxRootToolCalls"] = "64",
            ["Runtime:Limits:MaxRootIterations"] = "40",
            ["Runtime:Limits:MaxPaidToolCallsPerRun"] = "2",
            ["Runtime:Limits:MaxRunCostUsd"] = "0.75"
        }));

        using var provider = services.BuildServiceProvider();
        var limits = provider.GetRequiredService<RuntimeLimits>();
        Assert.Equal(16, limits.MaxIterations);
        Assert.Equal(32, limits.MaxToolCalls);
        Assert.Equal(64, limits.MaxRootToolCalls);
        Assert.Equal(40, limits.MaxRootIterations);
        Assert.Equal(2, limits.MaxPaidToolCallsPerRun);
        Assert.Equal(0.75m, limits.MaxRunCostUsd);

        var defaults = new ServiceCollection();
        defaults.AddLogging();
        defaults.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>()));
        using var defaultProvider = defaults.BuildServiceProvider();
        var defaultLimits = defaultProvider.GetRequiredService<RuntimeLimits>();
        Assert.Null(defaultLimits.MaxRootToolCalls);
        Assert.Null(defaultLimits.MaxRootIterations);
        Assert.Null(defaultLimits.MaxPaidToolCallsPerRun);
        Assert.Equal(5.00m, defaultLimits.MaxRunCostUsd);
        Assert.Equal(1, defaultLimits.ModelCallRetries);
    }

    [Fact]
    public void TheRunCostCeilingCanBeTurnedOffAndTheModelCallRetrySetToZero()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Limits:MaxRunCostUsd"] = "none",
            ["Runtime:Limits:ModelCallRetries"] = "0"
        }));

        using var provider = services.BuildServiceProvider();
        var limits = provider.GetRequiredService<RuntimeLimits>();

        Assert.Null(limits.MaxRunCostUsd);
        Assert.Equal(0, limits.ModelCallRetries);
        Assert.Equal(5.00m, new RuntimeLimits().MaxRunCostUsd);
        Assert.Equal(1, RuntimeLimits.Default.ModelCallRetries);
    }

    [Fact]
    public void BindsMaxPausedTranscriptBytesAndRejectsNonPositiveValues()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>()));
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Equal(1_048_576, provider.GetRequiredService<RuntimeLimits>().MaxPausedTranscriptBytes);
        }

        var configured = new ServiceCollection();
        configured.AddLogging();
        configured.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Limits:MaxPausedTranscriptBytes"] = "2048"
        }));
        using (var provider = configured.BuildServiceProvider())
        {
            Assert.Equal(2048, provider.GetRequiredService<RuntimeLimits>().MaxPausedTranscriptBytes);
        }

        foreach (var value in new[] { "0", "-1" })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ServiceCollection().AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>
                {
                    ["Runtime:Limits:MaxPausedTranscriptBytes"] = value
                })));
        }
    }

    [Fact]
    public void RejectsNegativeLimitDuringComposition()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Limits:MaxToolCalls"] = "-1"
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddLariAgentExecutionRuntime(configuration));
    }

    [Fact]
    public void KeepsARuntimeLimitsRegisteredByTheHost()
    {
        var hostLimits = new RuntimeLimits(MaxIterations: 1);
        var services = new ServiceCollection();
        services.AddSingleton(hostLimits);

        services.AddLariAgentExecutionRuntime(CreateConfiguration(new Dictionary<string, string?>
        {
            ["Runtime:Limits:MaxIterations"] = "5"
        }));

        using var provider = services.BuildServiceProvider();
        Assert.Same(hostLimits, provider.GetRequiredService<RuntimeLimits>());
    }

    [Fact]
    public async Task ResolvedRuntimeUsesTheConfiguredLimits()
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");
        var services = CreateRuntimeServices(
            new Dictionary<string, string?> { ["Runtime:Limits:MaxIterations"] = "0" },
            new InMemoryAgentRegistry([agent]),
            Mock.Of<IToolInvoker>());

        using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<IAgentRuntime>();

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "hello") { TenantId = string.Empty },
                TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted
            && e.Message.Contains("without tool execution", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvedRuntimeUsesTheRegisteredStepStore()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [tools.Single(t => t.Name == "add")]);
        var stepStore = new CountingStepStore();
        var services = CreateRuntimeServices(
            new Dictionary<string, string?>(),
            new InMemoryAgentRegistry([agent]),
            new ReflectionToolInvoker(toolRegistry),
            toolRegistry);
        services.AddSingleton<IRunStepIdempotencyStore>(stepStore);

        using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<IAgentRuntime>();

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "tool-seq:add|{\"left\":2,\"right\":3}")
                {
                    TenantId = string.Empty,
                    ExecutionMode = AgentRunExecutionMode.Deterministic
                },
                TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, stepStore.Begun);
    }

    [Fact]
    public void RegistersRunMediaReferencesWithoutInMemoryRuntimeStores()
    {
        var toolRegistry = new InMemoryToolRegistry();
        var services = CreateRuntimeServices(
            new Dictionary<string, string?>(),
            new InMemoryAgentRegistry(),
            new ReflectionToolInvoker(toolRegistry),
            toolRegistry);

        using var provider = services.BuildServiceProvider();
        var references = provider.GetService<Lari.AI.Core.UserMedia.Ports.IRunMediaReferences>();

        Assert.IsType<Lari.AI.Runtime.Runs.Application.RunStoreMediaReferences>(references);
    }

    private static ServiceCollection CreateRuntimeServices(
        Dictionary<string, string?> settings,
        IAgentRegistry agentRegistry,
        IToolInvoker toolInvoker,
        InMemoryToolRegistry? toolRegistry = null)
    {
        var chatStore = new InMemoryChatStore();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(agentRegistry);
        services.AddSingleton<IChatClientProvider>(new DefaultChatClientProvider());
        services.AddSingleton<IRunStore>(new InMemoryRunStore());
        services.AddSingleton<IRunEventBus>(new InMemoryRunEventBus());
        services.AddSingleton<IToolRegistry>(toolRegistry ?? new InMemoryToolRegistry(agentRegistry));
        services.AddSingleton(toolInvoker);
        services.AddSingleton<IChatSessionStore>(chatStore);
        services.AddSingleton<IChatMessageStore>(chatStore);
        services.AddSingleton<ILariAuthorizationService>(new DefaultAuthorizationService());
        services.AddSingleton<IAgentTopologyResolver>(new DefaultAgentTopologyResolver(agentRegistry));
        services.AddSingleton<ISkillCatalog>(new InMemorySkillCatalog());
        services.AddSingleton<ISkillActivationStore>(new InMemorySkillActivationStore());

        services.AddLariAgentExecutionRuntime(CreateConfiguration(settings));
        return services;
    }

    private sealed class ReflectionToolHost
    {
        [Description("Adds two integers.")]
        [ToolName("add")]
        public int Add(
            [Description("Left operand")] int left,
            [Description("Right operand")] int right)
            => left + right;
    }

    private sealed class CountingStepStore : IRunStepIdempotencyStore
    {
        private readonly InMemoryRunStepIdempotencyStore _inner = new();
        private int _begun;

        public int Begun => _begun;

        public ValueTask<bool> TryBeginAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _begun);
            return _inner.TryBeginAsync(runId, stepType, stepKey, cancellationToken);
        }

        public ValueTask CompleteAsync(AgentRunId runId, string stepType, string stepKey, string response, bool isError, CancellationToken cancellationToken = default)
            => _inner.CompleteAsync(runId, stepType, stepKey, response, isError, cancellationToken);

        public ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
            => _inner.RemoveExpiredAsync(completedBefore, cancellationToken);

        public ValueTask<RunStepIdempotencyRecord?> GetAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default)
            => _inner.GetAsync(runId, stepType, stepKey, cancellationToken);
    }

    private static IConfiguration CreateConfiguration(Dictionary<string, string?>? settings = null)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();
}
