using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class AgentRunTemperatureOverrideTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunAsync_UsesRequestTemperatureOverrideOverAgentDefinition()
    {
        var recording = new RecordingTemperatureChatClient();
        var agent = AgentDefinitions.CreateDefault("writer", "Write clearly.") with
        {
            ModelId = "test-model",
            Temperature = 0.7f
        };
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(recording),
            runStore: new InMemoryRunStore(),
            runEventBus: new InMemoryRunEventBus());

        await foreach (var _ in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "draft a title")
            {
                TenantId = "tenant-a",
                TemperatureOverride = 0.2f
            },
            Ct))
        {
        }

        Assert.Equal(0.2f, recording.LastTemperature);
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(2.1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public async Task RunAsync_RejectsOutOfRangeTemperatureOverride(float invalidTemperature)
    {
        var agent = AgentDefinitions.CreateDefault("writer", "Write clearly.");
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(),
            runStore: new InMemoryRunStore(),
            runEventBus: new InMemoryRunEventBus());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await foreach (var _ in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "hello")
                {
                    TenantId = "tenant-a",
                    TemperatureOverride = invalidTemperature
                },
                Ct))
            {
            }
        });
    }

    private sealed class RecordingTemperatureChatClient : IChatClient
    {
        public float? LastTemperature { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastTemperature = options?.Temperature;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastTemperature = options?.Temperature;
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
