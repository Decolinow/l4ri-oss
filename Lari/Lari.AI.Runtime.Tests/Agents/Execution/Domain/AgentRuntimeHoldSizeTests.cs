using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The hold of a native model call is what the call can cost: the messages it sends, the tool schemas the provider counts
/// against the same window and the output the agent may produce (its cap). The pre-flight estimate of the admin screen uses the same parts.
/// </summary>
public sealed class AgentRuntimeHoldSizeTests
{
    private static async IAsyncEnumerable<ChatResponseUpdate> Stream()
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("ok") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }) } };
        await Task.CompletedTask;
    }

    private static Mock<IChatClient> Chat()
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => Stream());
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        return client;
    }

    private static async Task<(List<AgentRunEvent> Events, Mock<IChatClient> Chat)> RunAsync(AgentDefinition agent, decimal tokenLimit)
    {
        var token = TestContext.Current.CancellationToken;
        var budgets = new InMemoryBudgetStore();
        await budgets.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: tokenLimit, Period: BudgetPeriod.Monthly), token);
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var chat = Chat();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(),
            budgetService: new BudgetService(budgets, new InMemoryEmbeddingUsageStore()));

        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "hello") { TenantId = "tenant-1", UserId = "user-1", RunId = Guid.CreateVersion7() }, token)
            .ToListAsync(cancellationToken: token);
        return (events, chat);
    }

    [Fact]
    public async Task ARunTeachesTheEstimateFromTheInputTokensTheProviderReports()
    {
        var token = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("Calibrated", "d", "Be brief.");
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var chat = Chat();
        chat.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => Counted(100_000));
        var options = new RuntimeContextOptions { CalibrateFromUsage = true };
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            contextOptions: options);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, new string('x', 8_000)) { TenantId = "tenant-1", UserId = "user-1" }, token)
            .ToListAsync(cancellationToken: token);

        Assert.Equal(1.5, options.Resolve(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha")).CharactersPerToken);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Counted(long inputTokens)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("ok") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = inputTokens, OutputTokenCount = 5 }) } };
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ModelCallHoldIncludesTheOutputCap()
    {
        // The input is a few dozen tokens, far under 500; the agent may produce 800, so the call cannot be guaranteed to fit.
        var agent = AgentDefinitions.CreateDefault("Capped", "d", "Be brief.") with { MaxOutputTokens = 800 };

        var (events, chat) = await RunAsync(agent, tokenLimit: 500);

        Assert.Contains(events, item => item.Type == AgentRunEventType.BudgetExceeded);
        chat.Verify(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ModelCallHoldWithoutACapIsTheInputPlusTheOutputCeilingOfTheHost()
    {
        // The model may produce up to the host's reserved output (2,000 by default) when the agent sets no cap.
        var agent = AgentDefinitions.CreateDefault("Uncapped", "d", "Be brief.");

        var (refused, refusedChat) = await RunAsync(agent, tokenLimit: 500);
        var (admitted, admittedChat) = await RunAsync(agent, tokenLimit: 5_000);

        Assert.Contains(refused, item => item.Type == AgentRunEventType.BudgetExceeded);
        refusedChat.Verify(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(admitted, item => item.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains(admitted, item => item.Type == AgentRunEventType.RunCompleted);
        admittedChat.Verify(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ModelCallHoldWithACapAboveTheHostReserveIsTheAgentCap()
    {
        // The 50,000 of the agent is sent to the model as it is, so a 5,000-token limit cannot hold the call.
        var agent = AgentDefinitions.CreateDefault("TooHigh", "d", "Be brief.") with { MaxOutputTokens = 50_000 };

        var (events, chat) = await RunAsync(agent, tokenLimit: 5_000);

        Assert.Contains(events, item => item.Type == AgentRunEventType.BudgetExceeded);
        chat.Verify(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ModelCallHoldIncludesTheToolSchemas()
    {
        var bigTool = new ToolDescriptor("big_tool", new string('d', 4_000), [new ToolParameterDescriptor("a", new string('x', 2_000), "string", true)]);
        var agent = AgentDefinitions.CreateDefault("Tooled", "d", "Be brief.", tools: [bigTool]);

        var (events, chat) = await RunAsync(agent, tokenLimit: 500);

        // The schema alone is well over 500 tokens: the hold counts it, as the provider does.
        Assert.Contains(events, item => item.Type == AgentRunEventType.BudgetExceeded);
        chat.Verify(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
