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

/// <summary>The opt-in batching of answer text: fewer events, the same text in the same order, nothing held back at the end.</summary>
public sealed class AgentRuntimeOutputDeltaCoalescingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Chunks = ["Hel", "lo ", "wor", "ld", "!"];

    [Fact]
    public async Task ByDefaultEveryChunkIsItsOwnEvent()
    {
        var deltas = await DeltasAsync(TimeSpan.Zero);

        Assert.Equal(Chunks, deltas);
    }

    [Fact]
    public async Task WithAnIntervalTheFirstChunkGoesOutAtOnceAndTheRestIsOneEventWithTheSameText()
    {
        var deltas = await DeltasAsync(TimeSpan.FromHours(1));

        Assert.Equal(["Hel", "lo world!"], deltas);
        Assert.Equal("Hello world!", string.Concat(deltas));
    }

    private static async Task<List<string>> DeltasAsync(TimeSpan interval)
    {
        var sessionStore = new InMemoryChatStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("CoalesceAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: Ct);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(new Chunked()),
            sessionStore: sessionStore,
            runtimeLimits: new RuntimeLimits { OutputDeltaCoalesceInterval = interval });
        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { SessionId = sessionId.ToString(), TenantId = "tenant-1" },
                cancellationToken: Ct)
            .ToListAsync(cancellationToken: Ct);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        return events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message).ToList();
    }

    private sealed class Chunked : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var chunk in Chunks)
            {
                yield return new ChatResponseUpdate { Contents = { new TextContent(chunk) } };
            }

            yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 }) } };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("p", new Uri("https://example.invalid"), "m") : null;

        public void Dispose() { }
    }
}
