using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Voice;

public sealed class SpokenReplyInstructionTests
{
    private const string TenantId = "tenant-a";
    private const string Marker = "[Spoken message]";

    [Theory]
    [InlineData(InputOrigin.VoiceTranscript)]
    [InlineData(InputOrigin.ChannelVoiceNote)]
    [InlineData(InputOrigin.AlexaVoice)]
    public async Task ASpokenMessageAsksForAShortAnswerOutsideTheSystemPrompt(InputOrigin origin)
    {
        var typed = await RunAsync(InputOrigin.Typed, new InMemoryChatStore(), Guid.NewGuid());
        var spoken = await RunAsync(origin, new InMemoryChatStore(), Guid.NewGuid());

        Assert.DoesNotContain(typed, message => message.Contains(Marker, StringComparison.Ordinal));
        var note = Assert.Single(spoken, message => message.Contains(Marker, StringComparison.Ordinal));
        Assert.StartsWith("user|", note);
        Assert.Equal(typed.Where(IsSystem), spoken.Where(IsSystem));
        Assert.Equal("user|One", spoken[^1]);
    }

    [Fact]
    public async Task TheStoredNoteIsHiddenFromThePerson()
    {
        var store = new InMemoryChatStore();
        var session = Guid.NewGuid();
        await RunAsync(InputOrigin.VoiceTranscript, store, session);

        var records = await store.GetHistoryAsync(session, TenantId, cancellationToken: TestContext.Current.CancellationToken);
        var note = Assert.Single(records, record => record.Content?.StartsWith(Marker, StringComparison.Ordinal) == true);

        Assert.True(ChatMessageKinds.IsContextBlock(note));
    }

    private static bool IsSystem(string message) => message.StartsWith("system|", StringComparison.Ordinal);

    private static async Task<List<string>> RunAsync(InputOrigin origin, InMemoryChatStore store, Guid session)
    {
        var agent = AgentDefinitions.CreateDefault("helper", "Helps.", "You help.") with { TenantId = TenantId };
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
            sessionStore: null);

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "One") { TenantId = TenantId, UserId = "user-a", SessionId = session.ToString(), InputOrigin = origin },
                TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        return sent;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }
}
