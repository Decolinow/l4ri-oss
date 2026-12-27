using System.Runtime.CompilerServices;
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

/// <summary>Instructions that change mid-conversation, for a client that takes system messages between turns.</summary>
public sealed class MidConversationSystemTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Recorder(bool takesSystemMessages) : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Requests.Add(messages.ToList());
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => takesSystemMessages && serviceType == typeof(Func<string?, bool>) && serviceKey is "lari.system.mid_conversation"
                ? (Func<string?, bool>)(_ => true)
                : null;

        public void Dispose()
        {
        }
    }

    private static async Task<(Recorder Client, InMemoryChatStore Chat, Guid SessionId)> TwoTurnsAsync(bool takesSystemMessages)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Clerk", "Desc", "Answer in English.");
        registry.Register(agent);
        var client = new Recorder(takesSystemMessages);
        var chat = new InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(client), sessionStore: chat, messageStore: chat);
        var sessionId = Guid.NewGuid();

        foreach (var (prompt, input) in new[] { ("Answer in English.", "first"), ("Answer in French.", "second") })
        {
            registry.Register(agent with { SystemPrompt = prompt });
            await runtime.RunAsync(new AgentRunRequest(agent.Id, input) { TenantId = string.Empty, SessionId = sessionId.ToString() }, Ct)
                .ToListAsync(Ct);
        }

        return (client, chat, sessionId);
    }

    [Fact]
    public async Task ChangedInstructions_AreSentAsASystemMessage_AndTheSystemFieldStays()
    {
        var (client, chat, sessionId) = await TwoTurnsAsync(takesSystemMessages: true);

        var second = client.Requests[^1];
        Assert.Equal(client.Requests[0][0].Text, second[0].Text);
        var update = Assert.Single(second.Skip(1), m => m.Role == ChatRole.System);
        Assert.Contains("Answer in French.", update.Text, StringComparison.Ordinal);
        var records = await chat.GetHistoryAsync(sessionId, string.Empty, 50, Ct);
        Assert.Equal(2, records.Count(ChatMessageKinds.IsSystemRecord));
    }

    [Fact]
    public async Task AClientThatDoesNotTakeThem_GetsTheNewInstructionsInTheSystemMessage()
    {
        var (client, chat, sessionId) = await TwoTurnsAsync(takesSystemMessages: false);

        var second = client.Requests[^1];
        Assert.Contains("Answer in French.", second[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(second.Skip(1), m => m.Role == ChatRole.System);
        Assert.DoesNotContain(await chat.GetHistoryAsync(sessionId, string.Empty, 50, Ct), ChatMessageKinds.IsSystemRecord);
    }
}
