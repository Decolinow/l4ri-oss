using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public class AgentRuntimeTests
{
    private static (InMemoryAgentRegistry Registry, AgentDefinition Agent) CreateRegisteredAgent(
        string name = "assistant",
        string description = "Helpful assistant",
        string? systemPrompt = null,
        IReadOnlyList<AgentSubagentDefinition>? subAgents = null,
        IReadOnlyList<ToolDescriptor>? tools = null)
    {
        var agent = AgentDefinitions.CreateDefault(
            name, description, systemPrompt, subAgents: subAgents, tools: tools);
        var registry = new InMemoryAgentRegistry([agent]);
        return (registry, agent);
    }

    private static AgentRunRequest Request(AgentDefinition agent, string input)
        => new(agent.Id, input) { TenantId = string.Empty };

    [Fact]
    public async Task CreateDefault_ExposesSystemPromptSubagentsAndTools()
    {
        var subagent = new AgentSubagentDefinition("planner", "Plans the next step");
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tool = tools.Single(t => t.Name == "add");

        var agent = AgentDefinitions.CreateDefault(
            "assistant",
            "Helpful assistant",
            systemPrompt: "You are a careful assistant.",
            subAgents: [subagent],
            tools: [tool]);

        Assert.Equal("You are a careful assistant.", agent.SystemPrompt);
        Assert.Single(agent.SubAgents);
        Assert.Single(agent.Tools);
        Assert.Equal("planner", agent.SubAgents[0].Name);
        Assert.Equal("add", agent.Tools[0].Name);
    }

    [Fact]
    public async Task RunAsync_EmitsTextEventsAndCompletes()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.NotEmpty(events);
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    private sealed class SpyContextCompactor : IContextCompactor
    {
        private readonly ExtractiveContextCompactor _inner = new();

        public int CallCount { get; private set; }

        public RuntimeContextBudget? LastBudget { get; private set; }

        public ValueTask<IReadOnlyList<ChatMessage>> CompactAsync(
            IReadOnlyList<ChatMessage> messages,
            int maxTokens,
            RuntimeContextBudget budget,
            ITokenCounter tokenCounter,
            string? tenantId,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastBudget = budget;
            return _inner.CompactAsync(messages, maxTokens, budget, tokenCounter, tenantId, cancellationToken);
        }
    }

    [Fact]
    public async Task RunAsync_RoutesContextAssemblyThroughTheInjectedCompactor()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var compactor = new SpyContextCompactor();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hi there."))));
        // The compactor only runs when the transcript exceeds the budget, so the
        // input is large enough to overflow a deliberately small one.
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            contextCompactor: compactor,
            contextOptions: new RuntimeContextOptions { MaxInputTokens = 256, ReservedOutputTokens = 128 });

        await foreach (var _ in runtime.RunAsync(Request(agent, new string('x', 2_000)), CancellationToken.None))
        {
        }

        Assert.True(compactor.CallCount > 0);
    }

    [Fact]
    public async Task RunAsync_ResolvesTheContextProfileOfTheAgentsModel()
    {
        var (registry, agent) = CreateRegisteredAgent();
        agent = agent with { ModelId = "agent-model" };
        registry.Register(agent);
        var compactor = new SpyContextCompactor();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hi there."))));
        mockChatClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("p", new Uri("https://example.invalid"), "default-model"));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            contextCompactor: compactor,
            contextOptions: new RuntimeContextOptions
            {
                ModelProfiles = new Dictionary<string, RuntimeModelContextOptions>
                {
                    ["p/agent-model"] = new() { MaxInputTokens = 512, ReservedOutputTokens = 128 }
                }
            });

        await foreach (var _ in runtime.RunAsync(Request(agent, new string('x', 2_000)), CancellationToken.None))
        {
        }

        Assert.NotNull(compactor.LastBudget);
        Assert.Equal(384, compactor.LastBudget!.InputTokenBudget);
    }

    [Fact]
    public async Task RunAsync_WithinBudget_DoesNotInvokeTheCompactor()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var compactor = new SpyContextCompactor();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hi there."))));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            contextCompactor: compactor);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Equal(0, compactor.CallCount);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(ChatResponse response)
    {
        var message = response.Messages.FirstOrDefault();
        if (message != null)
        {
            yield return new ChatResponseUpdate
            {
                Role = message.Role,
                Contents = message.Contents,
                FinishReason = response.FinishReason
            };
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            yield return update;
        }

        await Task.CompletedTask;
    }

    [Fact]
    public async Task RunAsync_WhenModelStreamsReasoningContent_EmitsReasoningDeltaEventsBeforeTheOutputDeltas()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Let me think... ") { ProtectedData = "sig-1" }] },
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("weighing the options.") { ProtectedData = "sig-2" }] },
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Here is the answer.")] }));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        var reasoningEvents = events.Where(e => e.Type == AgentRunEventType.ReasoningDeltaProduced).ToList();
        Assert.Equal(2, reasoningEvents.Count);
        Assert.Equal("Let me think... ", reasoningEvents[0].Data);
        Assert.Equal("weighing the options.", reasoningEvents[1].Data);

        var lastReasoningIndex = events.FindLastIndex(e => e.Type == AgentRunEventType.ReasoningDeltaProduced);
        var firstOutputIndex = events.FindIndex(e => e.Type == AgentRunEventType.OutputDeltaProduced);
        Assert.True(lastReasoningIndex < firstOutputIndex, "reasoning deltas must precede the answer's output deltas");

        // ProtectedData is server-internal only: it must never ride the event stream.
        Assert.DoesNotContain(reasoningEvents, e => e.Data is string data && data.Contains("sig-"));
    }

    [Fact]
    public async Task RunAsync_WhenModelReturnsOnlyReasoning_FailsInsteadOfCompletingWithoutAnAnswer()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new TextReasoningContent("Planning without producing an answer.")]
                }));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Create a campaign."), CancellationToken.None))
        {
            events.Add(evt);
        }

        var failure = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Contains("No requested work was completed", failure.Message);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.OutputDeltaProduced);
    }

    [Fact]
    public async Task RunAsync_WhenModelStreamsReasoningContent_PersistsItOnTheAssistantMessageForProviderRoundTrip()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Reasoning part one. ") { ProtectedData = "sig-a" }] },
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Reasoning part two.") { ProtectedData = "sig-b" }] },
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Final answer.")] }));
        var messageStore = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            messageStore: messageStore);
        var request = Request(agent, "Hello") with { SessionId = sessionId.ToString() };

        await foreach (var _ in runtime.RunAsync(request, CancellationToken.None))
        {
        }

        var history = await messageStore.GetHistoryAsync(sessionId, string.Empty, cancellationToken: CancellationToken.None);
        var assistantMessage = history.Single(m => m.Role == ChatRole.Assistant);
        var reasoning = assistantMessage.AIContents.OfType<TextReasoningContent>().Single();

        Assert.Equal("Reasoning part one. Reasoning part two.", reasoning.Text);
        Assert.Equal("sig-asig-b", reasoning.ProtectedData);
        Assert.Equal("Final answer.", assistantMessage.Content);
    }

    [Fact]
    public async Task RunAsync_WhenUsageReportsReasoningTokens_RecordsThemOnTheUsageEvent()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Answer.")] },
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, ReasoningTokenCount = 42 })]
                }));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        var usageEvent = events.Single(e => e.Type == AgentRunEventType.UsageRecorded);
        var usage = Assert.IsType<LariUsageRecorded>(usageEvent.Data);
        Assert.Equal(42, usage.Tokens.ReasoningTokens);
    }

    [Fact]
    public async Task RunAsync_WhenUsageReportsCacheWriteTokens_RecordsThemAndBillsTheWriteRate()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Answer.")] },
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents =
                    [
                        new UsageContent(new UsageDetails
                        {
                            InputTokenCount = 10,
                            OutputTokenCount = 5,
                            AdditionalCounts = new AdditionalPropertiesDictionary<long>
                            {
                                ["cache_write_input_tokens"] = 1_000_000L
                            }
                        })
                    ]
                }));
        var pricingService = new Mock<IPricingService>();
        pricingService
            .Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing(
                "test-model",
                PricePer1MInput: 0m,
                PricePer1MOutput: 0m,
                PricePer1MCacheWrite: 2m));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            pricingService: pricingService.Object);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        var usageEvent = events.Single(e => e.Type == AgentRunEventType.UsageRecorded);
        var usage = Assert.IsType<LariUsageRecorded>(usageEvent.Data);
        Assert.Equal(1_000_000, usage.Tokens.CacheWriteTokens);
        Assert.Equal(2m, usage.EstimatedCost);
    }

    [Fact]
    public async Task RunAsync_WhenStrategyIsSummarizedAndHistoryOverflows_UsesTheConfiguredSummarizationClient()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mainClient = new Mock<IChatClient>();
        mainClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hi there."))));
        var summarizerClient = new Mock<IChatClient>();
        summarizerClient
            .Setup(c => c.GetResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Summary of earlier turns.")));

        var provider = new DefaultChatClientProvider(mainClient.Object);
        provider.RegisterClient("summarizer", summarizerClient.Object);
        var contextOptions = new RuntimeContextOptions
        {
            MaxHistoryTokens = 100,
            MaxHistoryMessages = 50,
            Strategy = CompactionStrategy.Summarized,
            SummarizationChatClientName = "summarizer"
        };
        var messageStore = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        for (var i = 0; i < 30; i++)
        {
            var role = i % 2 == 0 ? ChatRole.User : ChatRole.Assistant;
            await messageStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, role, DateTimeOffset.UtcNow.AddMinutes(i))
            {
                Content = $"Turn {i}: some conversational content to pad out the history token count.",
                TenantId = string.Empty
            }, CancellationToken.None);
        }

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: provider,
            messageStore: messageStore,
            contextOptions: contextOptions);
        var request = Request(agent, "Hello") with { SessionId = sessionId.ToString() };

        await foreach (var _ in runtime.RunAsync(request, CancellationToken.None))
        {
        }

        summarizerClient.Verify(
            c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }

    /// <summary>
    /// A real streaming <c>IChatClient</c> only starts making its HTTP call
    /// once enumeration begins (an <c>async IAsyncEnumerable</c> method body
    /// doesn't run until the first <c>MoveNextAsync</c>). Throwing
    /// synchronously from the mocked method itself, instead of from inside
    /// an async-iterator body, would bypass the runtime's retry try/catch
    /// (which wraps <c>MoveNextAsync</c>, not the initial call) and would
    /// not reproduce how a provider failure actually surfaces.
    /// </summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> ThrowingAsyncEnumerable(Exception exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162 // Unreachable code detected
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task RunAsync_WhenProviderRejectsPromptForContextLength_RetriesWithTighterCompactionAndSucceeds()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ThrowingAsyncEnumerable(new InvalidOperationException("This model's maximum context length is 8192 tokens.")))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Recovered after compaction."))));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Contains(events, e => e.Type == AgentRunEventType.ContextCompacted
            && e.Data is ContextCompactionRecorded { Reactive: true });
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ContextLimitExceeded);
        mockChatClient.Verify(
            c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task RunAsync_WhenProviderKeepsRejectingThePromptForContextLength_FailsTheRunAfterExhaustingRetries()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => ThrowingAsyncEnumerable(new InvalidOperationException("maximum context length exceeded")));
        var runtimeLimits = RuntimeLimits.Default with { MaxContextCompactionRetries = 2 };
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runtimeLimits: runtimeLimits);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Contains(events, e => e.Type == AgentRunEventType.ContextLimitExceeded);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.ContextCompacted));
        // One initial attempt plus one retry per MaxContextCompactionRetries.
        mockChatClient.Verify(
            c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(1 + runtimeLimits.MaxContextCompactionRetries));
    }

    [Fact]
    public async Task RunAsync_WhenToolUsesAreProvided_ReportsEachStepUnderItsToolUseId()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry);

        var events = await RunToListAsync(runtime, Request(agent, "tool-seq:alpha,beta") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Equal(["alpha", "beta"], CompletedToolUseIds(events));
        var output = RunOutput(events);
        Assert.Contains("Tool 'alpha' is not enabled", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tool 'beta' is not enabled", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_WhenParallelToolUsesAreProvided_ReportsEachStepUnderItsToolUseId()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry);

        var events = await RunToListAsync(runtime, Request(agent, "tool-parallel:alpha,beta") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Equal(["alpha", "beta"], CompletedToolUseIds(events));
        var output = RunOutput(events);
        Assert.Contains("Tool 'alpha' is not enabled", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tool 'beta' is not enabled", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_WhenAParallelPlanExceedsTheParallelLimit_RunsEveryToolInBatches()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runtimeLimits: RuntimeLimits.Default with { MaxParallelToolCalls = 2 });

        var events = await RunToListAsync(runtime, Request(agent, "tool-parallel:alpha,beta,gamma,delta,epsilon") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Equal(["alpha", "beta", "gamma", "delta", "epsilon"], CompletedToolUseIds(events));
    }

    [Fact]
    public async Task RunAsync_WithRunStoreAndEventBus_StoresAndPublishesRunLifecycle()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: runStore, runEventBus: eventBus);

        AgentRunId? runId = null;
        await foreach (var evt in runtime.RunAsync(Request(agent, "Hello"), CancellationToken.None))
        {
            runId ??= evt.RunId;
        }

        Assert.NotNull(runId);

        var persistedRun = await runStore.GetAsync(runId!, string.Empty, CancellationToken.None);
        var publishedEvents = new List<AgentRunEvent>();

        await foreach (var evt in eventBus.SubscribeAsync(runId!, cancellationToken: CancellationToken.None))
        {
            publishedEvents.Add(evt);
        }

        Assert.NotNull(persistedRun);
        Assert.Equal(AgentRunState.Completed, persistedRun!.State);
        Assert.NotEmpty(publishedEvents);
        Assert.Contains(publishedEvents, evt => evt.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_WhenRunWasPersistedBeforeExecution_UsesExistingCreatedRun()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var (registry, agent) = CreateRegisteredAgent();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(
                runId,
                agent.Id,
                agent.VersionId,
                AgentRunState.Created,
                "Hello",
                "default",
                DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runStore: runStore,
            runEventBus: eventBus);
        var request = new AgentRunRequest(agent.Id, "Hello")
        {
            RunId = runId.Value,
            TenantId = "default"
        };

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(request, CancellationToken.None))
        {
            events.Add(evt);
        }

        var persistedRun = await runStore.GetAsync(runId, "default", CancellationToken.None);
        Assert.Equal(AgentRunState.Completed, persistedRun?.State);
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunStarted);
        // The trace shows what the run was asked: the start event carries the user message.
        var started = events.First(evt => evt.Type == AgentRunEventType.RunStarted);
        Assert.Contains("\"input\":\"Hello\"", System.Text.Json.JsonSerializer.Serialize(started.Data));
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_WhenRunWasPersistedAsQueued_CompletesIt()
    {
        // A run left Queued by a crash is dispatched again like a Created one.
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var (registry, agent) = CreateRegisteredAgent();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Created, "Hello", "default", DateTimeOffset.UtcNow),
            cancellationToken: TestContext.Current.CancellationToken);
        await runStore.UpdateStateAsync(runId, AgentRunState.Queued, TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: runStore, runEventBus: eventBus);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { RunId = runId.Value, TenantId = "default" },
                TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(runId, "default", TestContext.Current.CancellationToken))?.State);
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_WhenTheStoredRunIsRunning_IsRefused()
    {
        // Two workers must not execute one run, and the refused worker must not end the run the other one executes.
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var (registry, agent) = CreateRegisteredAgent();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Created, "Hello", "default", DateTimeOffset.UtcNow),
            cancellationToken: TestContext.Current.CancellationToken);
        await runStore.UpdateStateAsync(runId, AgentRunState.Queued, TestContext.Current.CancellationToken);
        await runStore.UpdateStateAsync(runId, AgentRunState.Running, TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: runStore, runEventBus: eventBus);

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { RunId = runId.Value, TenantId = "default" },
                    TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken));

        Assert.Contains("cannot be started", error.Message, StringComparison.Ordinal);
        Assert.Equal(AgentRunState.Running, (await runStore.GetAsync(runId, "default", TestContext.Current.CancellationToken))?.State);
        Assert.Equal(0, await eventBus.GetLastSequenceAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsync_WhenMaxIterationsIsZero_DoesNotExecuteToolLoop()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runtimeLimits: new RuntimeLimits(MaxIterations: 0));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(Request(agent, "tool-seq:alpha,beta") with { ExecutionMode = AgentRunExecutionMode.Deterministic }, CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.ToolCallRequested);
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.ToolCallCompleted);
    }

    [Fact]
    public async Task RunAsync_WhenCancellationRequested_StoresCancelledStateAndPublishesCancellationEvent()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: runStore, runEventBus: eventBus);
        using var cancellationSource = new CancellationTokenSource();

        var runEnumerator = runtime.RunAsync(Request(agent, "Hello"), cancellationSource.Token)
            .GetAsyncEnumerator(cancellationSource.Token);
        Assert.True(await runEnumerator.MoveNextAsync());

        var runId = runEnumerator.Current.RunId;
        cancellationSource.Cancel();

        while (await runEnumerator.MoveNextAsync())
        {
        }

        var persistedRun = await runStore.GetAsync(runId, string.Empty, CancellationToken.None);
        var publishedEvents = new List<AgentRunEvent>();

        await foreach (var evt in eventBus.SubscribeAsync(runId, cancellationToken: CancellationToken.None))
        {
            publishedEvents.Add(evt);
        }

        Assert.NotNull(persistedRun);
        Assert.Equal(AgentRunState.Cancelled, persistedRun!.State);
        Assert.Contains(publishedEvents, evt => evt.Type == AgentRunEventType.RunCancelled);
        // A cancelled run has no final response.
        Assert.DoesNotContain("\"output\"", System.Text.Json.JsonSerializer.Serialize(
            publishedEvents.First(evt => evt.Type == AgentRunEventType.RunCancelled).Data));
    }

    [Fact]
    public async Task RunAsync_WhenMaxToolCallsIsOne_StopsAfterOneToolInvocation()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runtimeLimits: new RuntimeLimits(MaxToolCalls: 1));

        var events = await RunToListAsync(runtime, Request(agent, "tool-seq:alpha,beta") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Equal(["alpha"], CompletedToolUseIds(events));
        var output = RunOutput(events);
        Assert.Contains("Tool 'alpha' is not enabled", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("beta", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReflectionToolInvoker_RegistersToolsFromAttributesAndExecutesThem()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);

        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tool = tools.Single(t => t.Name == "add");
        Assert.Equal("Adds two integers.", tool.Description);
        Assert.Equal("left", tool.Parameters[0].Name);
        Assert.Equal("right", tool.Parameters[1].Name);

        var invoker = new ReflectionToolInvoker(toolRegistry);
        var runId = AgentRunId.Create();
        var context = new ToolInvocationContext("tool-use-1", "add", "{\"left\":2,\"right\":3}", runId, "default-tenant");
        var result = await invoker.InvokeAsync(context, CancellationToken.None);

        Assert.Equal("tool-use-1", result.ToolUseId);
        Assert.Equal("5", result.Response);
    }

    [Fact]
    public async Task RunAsync_WhenAgentToolsAreRegistered_InvokesToolWithArguments()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tool = tools.Single(t => t.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [tool]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(agentRegistry: agentRegistry, toolRegistry: toolRegistry);

        var events = await RunToListAsync(runtime, Request(agent, "tool-seq:add|{\"left\":2,\"right\":3}") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Equal(["add"], CompletedToolUseIds(events));
        Assert.Equal("5", RunOutput(events));
    }

    [Fact]
    public async Task AutoMode_DoesNotRunAToolPlanFromTheInput()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tool = tools.Single(t => t.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [tool]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(agentRegistry: agentRegistry, toolRegistry: toolRegistry);

        var events = await RunToListAsync(runtime, Request(agent, "tool-seq:add|{\"left\":2,\"right\":3}"));

        Assert.Empty(CompletedToolUseIds(events));
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.ToolCallRequested);
    }

    [Fact]
    public async Task ModelRun_RejectsARegisteredToolThatIsNotVisibleToTheAgent()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var allTools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var add = allTools.Single(tool => tool.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [add]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);

        var calls = 0;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                return calls == 1
                    ? ToAsyncEnumerable(new ChatResponse(
                        new ChatMessage(ChatRole.Assistant, string.Empty)
                        {
                            Contents = { new FunctionCallContent("call-secret", "secret") }
                        }) { FinishReason = ChatFinishReason.ToolCalls })
                    : ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
            });

        var events = new List<AgentRunEvent>();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Use only the tools you can see") { TenantId = string.Empty, ExecutionMode = AgentRunExecutionMode.Model },
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        Assert.Contains(events, evt => evt.Type == AgentRunEventType.ToolAuthorizationDenied
            && JsonSerializer.Serialize(evt.Data).Contains("tool_not_visible", StringComparison.Ordinal));
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.ToolCallStarted
            && evt.Message.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelRun_WhenTheStreamFailsAfterAToolRound_EndsFailedWithARunFailedEvent(bool providerBudgetRefusal)
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [tools.Single(t => t.Name == "add")]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runStore = new InMemoryRunStore();

        var calls = 0;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                return calls == 1
                    ? ToAsyncEnumerable(new ChatResponse(
                        new ChatMessage(ChatRole.Assistant, string.Empty)
                        {
                            Contents = { new FunctionCallContent("call-1", "add", new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 }) }
                        }) { FinishReason = ChatFinishReason.ToolCalls })
                    : FailingStream(providerBudgetRefusal
                        // A provider that refuses a call for its own credits (HTTP 402) maps to the BudgetExceeded category.
                        ? new LariException(LariErrorCategory.BudgetExceeded, "OpenRouter error (402): This request would exceed your available credits.")
                        : new InvalidOperationException("provider failure"));
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            runStore: runStore,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        var events = await RunToListAsync(
            runtime,
            new AgentRunRequest(agent.Id, "Add 2 and 3") { TenantId = string.Empty, ExecutionMode = AgentRunExecutionMode.Model });

        Assert.Equal(2, calls);
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.ToolCallCompleted);
        var failed = Assert.Single(events, evt => evt.Type == AgentRunEventType.RunFailed);
        Assert.Equal(AgentRunEventType.RunFailed, events[^1].Type);
        Assert.Equal(providerBudgetRefusal ? "OpenRouter error (402): This request would exceed your available credits." : "provider failure", failed.Message);
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.BudgetExceeded);
        var run = await runStore.GetAsync(failed.RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Failed, run!.State);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingStream(Exception exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162 // Unreachable code detected
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task ModelRun_DeniesACallWhoseDescriptorNoLongerResolves()
    {
        // The knowledge-base tool is exposed from the live registry only, never from agent.Tools.
        var descriptor = new ToolDescriptor("search_knowledge_base", "Searches the knowledge base.", []);
        var registry = new Mock<IToolRegistry>();
        registry
            .SetupSequence(r => r.GetDescriptorAsync("search_knowledge_base", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(descriptor))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(null));
        registry
            .Setup(r => r.GetDescriptorAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(null));
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant") with { KnowledgeBases = ["kb"] };
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var invoker = new Mock<IToolInvoker>();

        var calls = 0;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                return calls == 1
                    ? ToAsyncEnumerable(new ChatResponse(
                        new ChatMessage(ChatRole.Assistant, string.Empty)
                        {
                            Contents = { new FunctionCallContent("call-1", "search_knowledge_base") }
                        }) { FinishReason = ChatFinishReason.ToolCalls })
                    : ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
            });

        var events = new List<AgentRunEvent>();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: registry.Object,
            toolInvoker: invoker.Object);

        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Search") { TenantId = string.Empty, ExecutionMode = AgentRunExecutionMode.Model },
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        Assert.Contains(events, evt => evt.Type == AgentRunEventType.ToolAuthorizationDenied
            && JsonSerializer.Serialize(evt.Data).Contains("tool_descriptor_unavailable", StringComparison.Ordinal));
        invoker.Verify(
            i => i.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeterministicRun_RunsTheSameToolTwiceWithDifferentArguments()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var add = tools.Single(t => t.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [add]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(agentRegistry: agentRegistry, toolRegistry: toolRegistry);

        var events = await RunToListAsync(
            runtime,
            Request(agent, "tool-seq:add|{\"left\":1,\"right\":1},add|{\"left\":2,\"right\":3}") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        // The first call keeps the bare name and the second is "add#2"; the answers are in plan order.
        Assert.Equal(["add", "add#2"], CompletedToolUseIds(events));
        Assert.Equal("2 5", RunOutput(events));
    }

    [Fact]
    public async Task DeterministicRun_DoesNotTreatToolOutputAsAPlan()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        await toolRegistry.RegisterAsync(new PlanEmittingToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var agent = AgentDefinitions.CreateDefault(
            "assistant",
            "Helpful assistant",
            tools: [.. tools.Where(t => t.Name is "add" or "emit_plan")]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(agentRegistry: agentRegistry, toolRegistry: toolRegistry);

        var events = await RunToListAsync(
            runtime,
            Request(agent, "tool-seq:emit_plan") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        // Only the planned call ran; the plan its output spells out is plain text and is handed back as the answer.
        Assert.Equal(["emit_plan"], CompletedToolUseIds(events));
        Assert.Equal("tool-seq:add|{\"left\":2,\"right\":3}", RunOutput(events));
    }

    [Fact]
    public async Task DeterministicRun_DeniesAToolTheAgentDoesNotList()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var add = tools.Single(t => t.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [add]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        var events = await RunToListAsync(
            runtime,
            Request(agent, "tool-seq:secret") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Contains("is not enabled for agent", RunOutput(events), StringComparison.Ordinal);
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.ToolCallCompleted
            && JsonSerializer.Serialize(evt.Data).Contains("\"isError\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeterministicRun_DoesNotExecuteToolsThatRequireApproval()
    {
        var toolRegistry = new InMemoryToolRegistry();
        var host = new ApprovalToolHost();
        await toolRegistry.RegisterAsync(host, cancellationToken: TestContext.Current.CancellationToken);
        var destructiveTool = (await toolRegistry.ListAsync(
            ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken))
            .Single(tool => tool.Name == "delete_test");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [destructiveTool]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        var events = await RunToListAsync(
            runtime,
            new AgentRunRequest(agent.Id, "tool-seq:delete_test")
            { TenantId = string.Empty,
                ExecutionMode = AgentRunExecutionMode.Deterministic
            });

        Assert.Equal(0, host.Calls);
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.ApprovalRequested);
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.ToolCallCompleted
            && JsonSerializer.Serialize(evt.Data).Contains("\"isError\":true", StringComparison.Ordinal));
        Assert.Contains("requires human approval", RunOutput(events), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A chat client that answers anything, for tests about which loop runs.</summary>
    private static IChatClientProvider AnsweringChatClient()
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Answered."))));
        return new DefaultChatClientProvider(client.Object);
    }

    [Fact]
    public async Task ExecutionMode_Auto_UsesTheModelEvenWhenTheInputLooksLikeAPlan()
    {
        // A plan in the input is only text for the model; a plan is honoured in Deterministic mode alone.
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: AnsweringChatClient());

        var events = await RunToListAsync(runtime, Request(agent, "tool-seq:alpha"));

        Assert.Empty(CompletedToolUseIds(events));
        Assert.Equal("Answered.", RunOutput(events));
        Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task ExecutionMode_Deterministic_IgnoresAConfiguredModel()
    {
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: AnsweringChatClient());

        var events = await RunToListAsync(runtime, Request(agent, "tool-seq:alpha") with
        {
            ExecutionMode = AgentRunExecutionMode.Deterministic
        });

        Assert.Equal(["alpha"], CompletedToolUseIds(events));
        Assert.Contains("not enabled", RunOutput(events), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Answered.", RunOutput(events), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutionMode_Model_WithNoChatClient_FailsClosed()
    {
        // The point of the mode: a deployment that asked for reasoning and silently got a script
        // would report an investigation that never happened.
        var (registry, agent) = CreateRegisteredAgent();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry);

        var events = new List<AgentRunEvent>();
        var request = Request(agent, "tool-seq:alpha") with
        {
            ExecutionMode = AgentRunExecutionMode.Model
        };
        await foreach (var evt in runtime.RunAsync(request, CancellationToken.None))
        {
            events.Add(evt);
        }

        var failure = Assert.Single(events, evt => evt.Type == AgentRunEventType.RunFailed);
        Assert.Contains("model_execution_unavailable", JsonSerializer.Serialize(failure.Data), StringComparison.Ordinal);
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_WhenToolArgumentsAreNotJson_ReturnsAnErrorInsteadOfFailingTheRun()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tool = tools.Single(t => t.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [tool]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(agentRegistry: agentRegistry, toolRegistry: toolRegistry);

        // Trailing text after the argument object -- the shape a recorder can produce by
        // appending "focus=... hypothesis=..." to a plan whose last call ended in JSON. This used
        // to throw out of the invoker and take the whole run with it.
        var events = await RunToListAsync(
            runtime,
            Request(agent, "tool-seq:add|{\"left\":2,\"right\":3} focus=general") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(["add"], CompletedToolUseIds(events));
        Assert.Contains("not a JSON object", RunOutput(events), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_WhenOneToolCallHasBadArguments_TheRestOfThePlanStillRuns()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new ReflectionToolHost(), cancellationToken: TestContext.Current.CancellationToken);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tool = tools.Single(t => t.Name == "add");
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [tool]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runtime = new InMemoryAgentRuntime(agentRegistry: agentRegistry, toolRegistry: toolRegistry);

        var events = await RunToListAsync(
            runtime,
            Request(agent, "tool-seq:add|not-json,add|{\"left\":2,\"right\":3}") with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        // Both calls share the tool name, so the second is "add#2": what this asserts is that the second one ran at all,
        // and that it succeeded.
        Assert.Equal(["add", "add#2"], CompletedToolUseIds(events));
        var completed = events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted).ToList();
        Assert.Contains("\"isError\":true", JsonSerializer.Serialize(completed[0].Data), StringComparison.Ordinal);
        Assert.Contains("\"isError\":false", JsonSerializer.Serialize(completed[1].Data), StringComparison.Ordinal);
        Assert.EndsWith("5", RunOutput(events), StringComparison.Ordinal);
    }

    private static async Task<List<AgentRunEvent>> RunToListAsync(
        InMemoryAgentRuntime runtime, AgentRunRequest request)
    {
        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(request, TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        return events;
    }

    /// <summary>The tool-use id of every completed tool call, in the order the calls completed.</summary>
    private static List<string> CompletedToolUseIds(IEnumerable<AgentRunEvent> events) =>
        events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted)
            .Select(e => JsonSerializer.SerializeToElement(e.Data).GetProperty("toolUseId").GetString()!)
            .ToList();

    /// <summary>
    /// What the run answered, without the deterministic loop's echo prefix; for a plan it is the tool results in plan order,
    /// separated by a space.
    /// </summary>
    private static string RunOutput(IEnumerable<AgentRunEvent> events)
    {
        const string echo = "Echo: ";
        var text = string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message));
        return text.StartsWith(echo, StringComparison.Ordinal) ? text[echo.Length..] : text;
    }

    private sealed class ReflectionToolHost
    {
        [Description("Adds two integers.")]
        [ToolName("add")]
        public int Add(
            [Description("Left operand")] int left,
            [Description("Right operand")] int right)
        {
            return left + right;
        }

        [Description("A registered tool intentionally hidden from the test agent.")]
        [ToolName("secret")]
        public string Secret() => "should not run";
    }

    private sealed class PlanEmittingToolHost
    {
        [Description("Returns text that looks like a tool plan.")]
        [ToolName("emit_plan")]
        public string EmitPlan() => "tool-seq:add|{\"left\":2,\"right\":3}";
    }

    private sealed class ApprovalToolHost
    {
        public int Calls { get; private set; }

        [Description("A destructive test action.")]
        [LariTool("delete_test", Risk = ToolRisk.Destructive, RequiresApproval = true)]
        public string Delete()
        {
            Calls++;
            return "deleted";
        }
    }
}
