using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using System.Runtime.CompilerServices;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class ModelRecallCallTests
{
    private sealed class Script : IChatClient
    {
        public string? Answered;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(Next(messages)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var message = Next(messages);
            yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents };
        }

        private ChatMessage Next(IEnumerable<ChatMessage> messages)
        {
            var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().FirstOrDefault(content => content.CallId == "own");
            if (result is null)
            {
                return new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("own", "recall_memory")]);
            }

            Answered = result.Result?.ToString();
            return new ChatMessage(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task ARecallTheModelAsksFor_IsAnsweredByTheSameSearch()
    {
        var ct = TestContext.Current.CancellationToken;
        var memory = new Mock<IMemoryService>();
        memory.Setup(m => m.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MemorySearchResult("id-1", "The user's bank is Example Bank", 0.9, "session-1", "facts", 3, "matched", DateTimeOffset.UtcNow)]);
        var ranking = new InMemoryMemoryRankingPolicyStore();
        await ranking.UpsertAsync(MemoryRankingPolicy.CreateDefault("t1") with { AutoInjectIntoContext = true }, cancellationToken: ct);
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "You read.");
        var client = new Script();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(client),
            memoryContextInjector: new MemoryContextInjector(memory.Object, rankingPolicyStore: ranking) { RecallsAsToolResult = true });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "which bank?") { TenantId = "t1", UserId = "u1" }, ct).ToListAsync(ct);

        Assert.Contains("Example Bank", client.Answered, StringComparison.Ordinal);
    }
}
