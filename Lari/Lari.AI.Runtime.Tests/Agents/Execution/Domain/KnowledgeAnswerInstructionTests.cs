using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class KnowledgeAnswerInstructionTests
{
    private static async Task<string> SystemPromptOfARunAsync(AgentDefinition agent)
    {
        string? systemPrompt = null;
        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                systemPrompt = messages.FirstOrDefault(message => message.Role == ChatRole.System)?.Text;
                return Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object));

        await foreach (var _ in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "hello") { TenantId = string.Empty, ExecutionMode = AgentRunExecutionMode.Model },
            TestContext.Current.CancellationToken))
        {
        }

        return systemPrompt ?? string.Empty;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        await Task.Yield();
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    [Fact]
    public async Task AnAgentWithKnowledgeBases_IsToldToAnswerFromTheExcerptsAndCiteTheSource()
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant") with { KnowledgeBases = ["handbook"] };

        var prompt = await SystemPromptOfARunAsync(agent);

        Assert.Contains("handbook", prompt);
        Assert.Contains("Answer from the excerpts", prompt);
        Assert.Contains("name the source", prompt);
        Assert.Contains("say so instead of answering from memory", prompt);
    }

    [Fact]
    public async Task AnAgentWithoutKnowledgeBases_GetsNoKnowledgeInstruction()
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");

        var prompt = await SystemPromptOfARunAsync(agent);

        Assert.DoesNotContain("Answer from the excerpts", prompt);
    }
}
