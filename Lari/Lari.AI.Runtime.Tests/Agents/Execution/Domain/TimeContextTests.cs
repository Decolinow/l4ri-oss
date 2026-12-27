using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class TimeContextTests
{
    private const string TenantId = "tenant-a";

    [Theory]
    [InlineData(AgentTimeContext.Date, false)]
    [InlineData(AgentTimeContext.DateTime, true)]
    public async Task TheNextTurnStartsWithExactlyWhatTheFirstOneSent(AgentTimeContext mode, bool hasClockTime)
    {
        var store = new InMemoryChatStore();
        var clock = new Clock(DateTimeOffset.Parse("2026-12-21T14:05:00Z"));
        var agent = Agent(mode);
        var session = Guid.NewGuid();

        var first = await RunAsync(agent, store, session, "One", clock);
        clock.Now = clock.Now.AddDays(1);
        var second = await RunAsync(agent, store, session, "Two", clock);

        Assert.Equal(first.Count + 3, second.Count);
        Assert.Equal(first, second.Take(first.Count));
        var block = Assert.Single(first, message => message.Contains(ContextBudgetManager.TimeContextMarker, StringComparison.Ordinal));
        Assert.StartsWith("user|", block);
        Assert.Contains("2026-12-21", block);
        Assert.Equal(hasClockTime, block.Contains("14:05", StringComparison.Ordinal));
        Assert.Contains(second, message => message.Contains("2026-12-22", StringComparison.Ordinal));
        Assert.Equal("user|One", first[^1]);
    }

    [Fact]
    public async Task NoneAddsNothing()
    {
        var sent = await RunAsync(Agent(AgentTimeContext.None), new InMemoryChatStore(), Guid.NewGuid(), "One", new Clock(DateTimeOffset.UtcNow));

        Assert.DoesNotContain(sent, message => message.Contains(ContextBudgetManager.TimeContextMarker, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(AgentTimeContext.None, false)]
    [InlineData(AgentTimeContext.DateTime, true)]
    public async Task TheHostDefaultAppliesOnlyToAnAgentThatAsksForNothing(AgentTimeContext own, bool hasClockTime)
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-12-21T14:05:00Z"));

        var sent = await RunAsync(Agent(own), new InMemoryChatStore(), Guid.NewGuid(), "One", clock,
            new RuntimeContextOptions { DefaultTimeContext = AgentTimeContext.Date });

        var block = Assert.Single(sent, message => message.Contains(ContextBudgetManager.TimeContextMarker, StringComparison.Ordinal));
        Assert.Contains("2026-12-21", block);
        Assert.Equal(hasClockTime, block.Contains("14:05", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheStoredBlockIsHiddenFromThePersonAndDroppableByCompaction()
    {
        var store = new InMemoryChatStore();
        var session = Guid.NewGuid();
        await RunAsync(Agent(AgentTimeContext.Date), store, session, "One", new Clock(DateTimeOffset.UtcNow));

        var records = await store.GetHistoryAsync(session, TenantId, cancellationToken: TestContext.Current.CancellationToken);
        var block = Assert.Single(records, record => record.Content?.StartsWith(ContextBudgetManager.TimeContextMarker, StringComparison.Ordinal) == true);

        Assert.True(ChatMessageKinds.IsContextBlock(block));
        Assert.True(ContextBudgetManager.IsMemoryBlock(new ChatMessage(ChatRole.User, block.Content)));
    }

    private static AgentDefinition Agent(AgentTimeContext mode)
        => AgentDefinitions.CreateDefault("helper", "Helps.", "You help.") with { TenantId = TenantId, TimeContext = mode };

    private static async Task<List<string>> RunAsync(
        AgentDefinition agent, InMemoryChatStore store, Guid session, string input, TimeProvider clock,
        RuntimeContextOptions? context = null)
    {
        var sent = new List<string>();
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions _, CancellationToken _) =>
            {
                sent.AddRange(messages.Select(message => $"{message.Role.Value}|{message.Text}"));
                return Answer();
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            runStore: new InMemoryRunStore(),
            toolRegistry: new InMemoryToolRegistry(),
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            messageStore: store,
            sessionStore: null,
            timeProvider: clock,
            contextOptions: context);

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, input) { TenantId = TenantId, UserId = "user-a", SessionId = session.ToString() },
                TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        return sent;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
