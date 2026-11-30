using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.Infrastructure.InMemory;

public class DurableChatTests
{
    [Fact]
    public async Task RunAsync_WithSessionId_LoadsHistoryAndSavesMessages()
    {
        // Arrange
        var chatStore = new InMemoryChatStore();
        var registry = new InMemoryAgentRegistry();

        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var sessionId = Guid.NewGuid();
        var tenantId = "tenant-1";

        // Pre-populate history
        await chatStore.UpsertAsync(new ChatSession(sessionId, tenantId, DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);
        await chatStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow.AddMinutes(-5))
        {
            Content = "Hello",
            TenantId = tenantId
        }, cancellationToken: TestContext.Current.CancellationToken);
        await chatStore.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, DateTimeOffset.UtcNow.AddMinutes(-4))
        {
            Content = "Hi there!",
            TenantId = tenantId
        }, cancellationToken: TestContext.Current.CancellationToken);

        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((messages, options, ct) =>
            {
                // Verify history loading: should have System, User(Hello), Assistant(Hi there!), User(What's up?)
                var msgList = messages.ToList();
                Assert.Equal(4, msgList.Count);
                Assert.Equal("System Prompt", msgList[0].Text);
                Assert.Equal("Hello", msgList[1].Text);
                Assert.Equal("Hi there!", msgList[2].Text);
                Assert.Equal("What's up?", msgList[3].Text);

                return ToAsyncEnumerable("I am good.");
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            sessionStore: chatStore,
            messageStore: chatStore
        );

        var request = new AgentRunRequest(agent.Id, "What's up?")
        {
            SessionId = sessionId.ToString(),
            TenantId = tenantId
        };

        // Act
        var result = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var history = await chatStore.GetHistoryAsync(sessionId, tenantId, cancellationToken: TestContext.Current.CancellationToken);
        // Should have: Hello, Hi there!, What's up?, I am good.
        Assert.Equal(4, history.Count);
        Assert.Equal("What's up?", history[2].Content);
        Assert.Equal("I am good.", history[3].Content);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

}
