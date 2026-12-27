using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A stream that breaks after text was shown: the text is kept as an interrupted answer and the failure says the run can continue.</summary>
public sealed class AgentRuntimeInterruptedAnswerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABrokenStreamAfterTextKeepsTheTextAsAnInterruptedMessageAndSaysSo()
    {
        var store = new InMemoryChatStore();
        var (events, sessionId) = await RunAsync(store, new BreaksAfterText("Half an ans", afterText: true));

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        var data = System.Text.Json.JsonSerializer.Serialize(failed.Data);
        Assert.Contains("\"partialOutput\":true", data);
        Assert.Contains("\"canContinue\":true", data);
        Assert.Contains("\"partialOutputCharacters\":11", data);

        var messages = await store.GetHistoryAsync(sessionId, "tenant-1", 50, Ct);
        var kept = Assert.Single(messages, m => m.Role == ChatRole.Assistant);
        Assert.Equal("Half an ans", kept.Content);
        Assert.True(ChatMessageKinds.IsInterrupted(kept));
    }

    [Fact]
    public async Task AFailureBeforeAnyTextKeepsNothingAndDoesNotClaimAPartialAnswer()
    {
        var store = new InMemoryChatStore();
        var (events, sessionId) = await RunAsync(store, new BreaksAfterText(string.Empty, afterText: false));

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain("partialOutput", System.Text.Json.JsonSerializer.Serialize(failed.Data));
        var messages = await store.GetHistoryAsync(sessionId, "tenant-1", 50, Ct);
        Assert.DoesNotContain(messages, m => m.Role == ChatRole.Assistant);
    }

    private static async Task<(List<AgentRunEvent> Events, Guid SessionId)> RunAsync(InMemoryChatStore store, IChatClient client)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("InterruptedAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: Ct);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client),
            sessionStore: store,
            messageStore: store);
        var events = new List<AgentRunEvent>();
        try
        {
            await foreach (var e in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { SessionId = sessionId.ToString(), TenantId = "tenant-1" }, cancellationToken: Ct))
            {
                events.Add(e);
            }
        }
        catch (InvalidOperationException)
        {
            // The failure is rethrown to the caller after the run ended.
        }

        return (events, sessionId);
    }

    private sealed class BreaksAfterText(string text, bool afterText) : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (afterText)
            {
                yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
            }

            throw new InvalidOperationException("connection reset");
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("p", new Uri("https://example.invalid"), "m") : null;

        public void Dispose() { }
    }
}
