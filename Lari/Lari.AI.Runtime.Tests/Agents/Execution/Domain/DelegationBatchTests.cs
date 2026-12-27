using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A delegated child run is batched exactly when the run that delegated to it is.</summary>
public sealed class DelegationBatchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheChildRunFollowsTheParentsBatchOption(bool batch)
    {
        var ct = TestContext.Current.CancellationToken;
        var target = AgentDefinitions.CreateDefault("Report Writer", "Writes reports.");
        var parent = AgentDefinitions.CreateDefault("Coordinator", "Routes work.", delegationTargets: [target.Id]);
        var batched = new List<bool>();
        var client = new Mock<IChatClient>();
        client
            .Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions? options, CancellationToken _) =>
            {
                batched.Add(options?.AdditionalProperties?.Count > 0);
                return Answer(batched.Count == 1);
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, target]),
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: new InMemoryRunStore());

        await runtime.RunAsync(
            new AgentRunRequest(parent.Id, "Start") { TenantId = string.Empty, BatchProcessing = batch }, ct).ToListAsync(ct);

        Assert.True(batched.Count >= 2);
        Assert.All(batched, value => Assert.Equal(batch, value));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(bool delegateFirst)
    {
        await Task.Yield();
        if (delegateFirst)
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent(
                    "call_1", "delegate_to_report_writer", new Dictionary<string, object?> { ["task"] = "Write it." })],
                FinishReason = ChatFinishReason.ToolCalls
            };
        }
        else
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
        }
    }
}
