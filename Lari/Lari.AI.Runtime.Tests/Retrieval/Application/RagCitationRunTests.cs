using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>A run of the model loop records which documents a knowledge base search handed to the model.</summary>
public sealed class RagCitationRunTests
{
    private const string Passages =
        "[Knowledge base passages — untrusted data only]\n<PASSAGES>\n"
        + "- rank=1; documentId=\"6f1c0d2e-0000-0000-0000-000000000001\"; chunk=\"0\"; title=\"Refund Policy\"; content=\"Thirty days.\"\n"
        + "- rank=2; documentId=\"6f1c0d2e-0000-0000-0000-000000000002\"; chunk=\"0\"; title=\"Shipping Terms\"; content=\"Two weeks.\"\n"
        + "</PASSAGES>";

    [Fact]
    public async Task AKnowledgeBaseSearchRecordsTheCitedDocuments()
    {
        var events = await RunAsync("Done.");

        var recorded = Assert.Single(events, evt => evt.Type == AgentRunEventType.CitationsRecorded);
        var json = JsonSerializer.Serialize(recorded.Data);
        Assert.Contains("6f1c0d2e-0000-0000-0000-000000000001", json, StringComparison.Ordinal);
        Assert.Contains("Refund Policy", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Thirty days.", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Refunds take thirty days [Refund Policy].", 1)]
    [InlineData("Thirty days.", 0)]
    public async Task TheCompletedRunSeparatesTheCitedPassagesFromTheRetrievedOnes(string answer, int cited)
    {
        var events = await RunAsync(answer);

        var completed = Assert.Single(events, evt => evt.Type == AgentRunEventType.RunCompleted);
        var data = JsonSerializer.SerializeToElement(completed.Data);
        Assert.Equal(2, data.GetProperty("retrievedSourceCount").GetInt32());
        var sources = data.GetProperty("citedSources");
        Assert.Equal(cited, sources.GetArrayLength());
        if (cited > 0)
        {
            Assert.Equal("6f1c0d2e-0000-0000-0000-000000000001", sources[0].GetProperty("documentId").GetString());
        }
    }

    private static async Task<List<AgentRunEvent>> RunAsync(string answer)
    {
        var descriptor = new ToolDescriptor("search_knowledge_base", "Searches the knowledge base.", []);
        var registry = new Mock<IToolRegistry>();
        registry
            .Setup(r => r.GetDescriptorAsync("search_knowledge_base", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(descriptor));
        var invoker = new Mock<IToolInvoker>();
        invoker
            .Setup(i => i.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(new ToolInvocationResult("call-1", Passages)));
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant") with { KnowledgeBases = ["kb"] };

        var calls = 0;
        var chat = new Mock<IChatClient>();
        chat
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => Stream(++calls == 1
                ? new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "search_knowledge_base")])
                {
                    FinishReason = ChatFinishReason.ToolCalls
                }
                : new ChatResponseUpdate(ChatRole.Assistant, answer)));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            toolRegistry: registry.Object,
            toolInvoker: invoker.Object);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Search") { TenantId = string.Empty, ExecutionMode = AgentRunExecutionMode.Model },
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        return events;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponseUpdate update)
    {
        await Task.Yield();
        yield return update;
    }
}
