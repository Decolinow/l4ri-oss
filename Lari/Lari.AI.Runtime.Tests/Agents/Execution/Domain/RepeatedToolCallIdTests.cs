using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A provider whose call ids are a hash of the name and arguments (Vertex) returns the same id for an identical call in a later round.
/// The step store of a run is keyed by that id, so the second call would receive the first call's stored result and never run.
/// </summary>
public sealed class RepeatedToolCallIdTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CountingInvoker : IToolInvoker
    {
        public List<string> Ids { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Ids.Add(context.ToolUseId);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "result-" + Ids.Count));
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Call(string id, string tool)
    {
        var update = new ChatResponseUpdate();
        update.Contents.Add(new FunctionCallContent(id, tool, new Dictionary<string, object?> { ["filePath"] = "a.txt" }));
        yield return update;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    [Fact]
    public async Task IdenticalCallsWithTheSameProviderIdInDifferentRoundsBothReachTheToolWithDistinctIds()
    {
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new("read_file", "reads", []) }
        };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        const string providerId = "read_file:0123456789abcdef";
        var scripted = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(
            [Call(providerId, "read_file"), Call(providerId, "read_file"), Reply("done")]);
        var requests = new List<IReadOnlyList<ChatMessage>>();
        var mock = new Mock<IChatClient>();
        mock.Setup(client => client.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                requests.Add(messages.ToList());
                return scripted.Dequeue();
            });
        var invoker = new CountingInvoker();
        var chatStore = new InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            toolInvoker: invoker,
            runStore: new InMemoryRunStore(),
            runEventBus: new InMemoryRunEventBus(),
            sessionStore: chatStore,
            messageStore: chatStore,
            runtimeLimits: RuntimeLimits.Default);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() },
                cancellationToken: Ct)
            .ToListAsync(Ct);

        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal(2, invoker.Ids.Count);
        Assert.NotEqual(invoker.Ids[0], invoker.Ids[1]);
        // The first round keeps the id the provider gave, so a retry of that response still finds its stored step.
        Assert.Equal(providerId, invoker.Ids[0]);
        // The result of each round is paired with the call of that round.
        var lastRequest = requests[^1];
        var callIds = lastRequest.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Select(call => call.CallId).ToArray();
        var resultIds = lastRequest.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => result.CallId).ToArray();
        Assert.Equal(callIds, resultIds);
        Assert.Equal(2, callIds.Distinct().Count());
    }
}
