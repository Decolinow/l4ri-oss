using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public class SessionOwnershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Harness
    {
        public InMemoryAgentRuntime Runtime { get; }
        public InMemoryChatStore Store { get; } = new();
        public AgentDefinition Agent { get; }
        public List<string> SeenText { get; } = [];

        public Harness()
        {
            var registry = new InMemoryAgentRegistry();
            Agent = AgentDefinitions.CreateDefault("OwnershipAgent", "Desc", "System Prompt");
            registry.Register(Agent);

            var client = new Mock<IChatClient>();
            client
                .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
                {
                    SeenText.AddRange(messages.Select(m => m.Text));
                    return Reply("done");
                });

            Runtime = new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(client.Object),
                runStore: new InMemoryRunStore(),
                sessionStore: Store,
                messageStore: Store);
        }

        public Task<List<AgentRunEvent>> RunAsync(string tenantId, string userId, Guid sessionId, string input = "hello")
            => Runtime.RunAsync(
                    new AgentRunRequest(Agent.Id, input) { TenantId = tenantId, UserId = userId, SessionId = sessionId.ToString() },
                    cancellationToken: Ct)
                .ToListAsync(cancellationToken: Ct).AsTask();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    [Fact]
    public async Task ModelRun_WithAnotherUsersSession_IsRefused()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        await harness.Store.UpsertAsync(new ChatSession(sessionId, "t", DateTimeOffset.UtcNow, "u1"), Ct);
        await harness.Store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            Content = "secret-u1",
            AIContents = [new TextContent("secret-u1")]
        }, Ct);

        var exception = await Assert.ThrowsAsync<LariException>(() => harness.RunAsync("t", "u2", sessionId));

        Assert.Equal(LariErrorCategory.Unauthorized, exception.Category);
        Assert.DoesNotContain(harness.SeenText, text => text.Contains("secret-u1"));
    }

    [Fact]
    public async Task ModelRun_WithTheSessionOwner_Runs()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        await harness.Store.UpsertAsync(new ChatSession(sessionId, "t", DateTimeOffset.UtcNow, "u1"), Ct);

        var events = await harness.RunAsync("t", "u1", sessionId);

        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced);
    }

    [Fact]
    public async Task ModelRun_WithASessionIdThatHasNoRecord_StillRuns()
    {
        var harness = new Harness();

        var events = await harness.RunAsync("t", "u2", Guid.NewGuid());

        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced);
    }

    [Fact]
    public async Task ModelRun_StoresTheTenantOnEveryMessage()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        await harness.Store.UpsertAsync(new ChatSession(sessionId, "t", DateTimeOffset.UtcNow, "u1"), Ct);

        await harness.RunAsync("t", "u1", sessionId);

        var stored = await harness.Store.GetHistoryAsync(sessionId, "t", 50, Ct);
        Assert.NotEmpty(stored);
        Assert.All(stored, message => Assert.Equal("t", message.TenantId));
    }

    [Fact]
    public async Task ModelRun_WithAnotherTenantsSessionId_SeesNoHistory()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        await harness.Store.UpsertAsync(new ChatSession(sessionId, "tenant-a", DateTimeOffset.UtcNow, "u1"), Ct);
        await harness.Store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            Content = "secret-a",
            TenantId = "tenant-a",
            AIContents = [new TextContent("secret-a")]
        }, Ct);

        await harness.RunAsync("tenant-b", "u1", sessionId);

        Assert.DoesNotContain(harness.SeenText, text => text.Contains("secret-a"));
    }

    [Fact]
    public async Task ModelRun_WithTheSameTenant_SeesTheStoredHistory()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        await harness.Store.UpsertAsync(new ChatSession(sessionId, "tenant-a", DateTimeOffset.UtcNow, "u1"), Ct);
        await harness.Store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            Content = "earlier-a",
            TenantId = "tenant-a",
            AIContents = [new TextContent("earlier-a")]
        }, Ct);

        await harness.RunAsync("tenant-a", "u1", sessionId);

        Assert.Contains(harness.SeenText, text => text.Contains("earlier-a"));
    }

    [Fact]
    public async Task ModelRun_DoesNotSeeMessagesStoredWithoutATenant()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        await harness.Store.UpsertAsync(new ChatSession(sessionId, "tenant-a", DateTimeOffset.UtcNow, "u1"), Ct);
        await harness.Store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            Content = "legacy-message",
            AIContents = [new TextContent("legacy-message")]
        }, Ct);

        await harness.RunAsync("tenant-a", "u1", sessionId);

        Assert.DoesNotContain(harness.SeenText, text => text.Contains("legacy-message"));
    }
}
