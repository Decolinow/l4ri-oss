using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// the run loop accumulates per-model token usage and
/// cost on the session while keeping totals consistent
/// (sum(model) == TotalUsage/TotalCost).
/// </summary>
public sealed class AgentRuntimePerModelUsageTests
{
    [Fact]
    public async Task RunAsync_AccumulatesPerModelUsageAcrossModelCalls()
    {
        var sessionStore = new InMemoryChatStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            cancellationToken: TestContext.Current.CancellationToken);

        var metadata = new ChatClientMetadata(
            "mock-provider",
            new Uri("https://example.invalid"),
            "model-alpha");
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => StreamWithUsage(30, 20));
        mockChatClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(metadata);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            sessionStore: sessionStore);

        var request = new AgentRunRequest(agent.Id, "Hello")
        {
            SessionId = sessionId.ToString(),
            TenantId = "tenant-1"
        };

        await runtime.RunAsync(
                request,
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        await runtime.RunAsync(
                request,
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var session = await sessionStore.GetAsync(sessionId, "tenant-1", TestContext.Current.CancellationToken);
        Assert.NotNull(session);

        var breakdown = Assert.Single(session!.ModelUsage);
        Assert.Equal("mock-provider|model-alpha", breakdown.Key);
        Assert.Equal(60, breakdown.Value.Tokens.InputTokens);
        Assert.Equal(40, breakdown.Value.Tokens.OutputTokens);
        Assert.Equal(100, breakdown.Value.Tokens.TotalTokens);
        Assert.Equal("mock-provider", breakdown.Value.Provider);
        Assert.Equal("model-alpha", breakdown.Value.ModelId);

        Assert.Equal(100, session.TotalUsage.TotalTokens);
        Assert.Equal(breakdown.Value.Tokens.TotalTokens, session.TotalUsage.TotalTokens);
        Assert.Equal(breakdown.Value.Cost, session.TotalCost);
    }

    [Fact]
    public async Task RunAsync_WithoutUsageDetails_CountsAnEstimateInTheSession()
    {
        var sessionStore = new InMemoryChatStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            cancellationToken: TestContext.Current.CancellationToken);

        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(StreamTextOnly());

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            sessionStore: sessionStore);

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { SessionId = sessionId.ToString(), TenantId = "tenant-1" },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var session = await sessionStore.GetAsync(sessionId, "tenant-1", TestContext.Current.CancellationToken);
        Assert.NotNull(session);
        // The provider reported nothing, so the session counts the estimate (about four characters per token), with no cost.
        var usage = Assert.Single(session!.ModelUsage).Value;
        Assert.True(usage.Tokens.TotalTokens > 0);
        Assert.Equal(usage.Tokens.TotalTokens, session.TotalUsage.TotalTokens);
        Assert.Equal(0m, session.TotalCost);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsage(int input, int output)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
        yield return new ChatResponseUpdate
        {
            Contents =
            {
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = input,
                    OutputTokenCount = output
                })
            }
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamTextOnly()
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
    }
}
