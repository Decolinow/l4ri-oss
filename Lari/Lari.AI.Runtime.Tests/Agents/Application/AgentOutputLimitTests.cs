using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>The output limit of an agent is the operator's cap and is sent as it is; an agent without one sends none, so the model is not held to a share of its window.</summary>
public sealed class AgentOutputLimitTests
{
    [Theory]
    [InlineData(5_000, 5_000)]
    [InlineData(64_000, 64_000)]
    [InlineData(500, 500)]
    public async Task AnAgentLimitIsSentAsItIs(int maxOutputTokens, int expected)
    {
        var model = await RunTwiceAsync(maxOutputTokens);

        Assert.All(model.MaxOutputTokens, sent => Assert.Equal(expected, sent));
    }

    [Fact]
    public async Task AnAgentWithoutALimitSendsNoOutputCap()
    {
        var model = await RunTwiceAsync(null);

        Assert.All(model.MaxOutputTokens, sent => Assert.Null(sent));
        Assert.NotEmpty(model.MaxOutputTokens);
    }

    private static async Task<RecordingModel> RunTwiceAsync(int? maxOutputTokens)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Writer", "Desc", "Write.") with { MaxOutputTokens = maxOutputTokens };
        registry.Register(agent);
        var model = new RecordingModel();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(model));

        for (var run = 0; run < 2; run++)
        {
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Write it.") { TenantId = "tenant-1", UserId = "user-1" },
                    cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        }

        return model;
    }

    private sealed class RecordingModel : IChatClient
    {
        public List<int?> MaxOutputTokens { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            MaxOutputTokens.Add(options?.MaxOutputTokens);
            await Task.Yield();
            yield return new ChatResponseUpdate { Contents = { new TextContent("done") } };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
