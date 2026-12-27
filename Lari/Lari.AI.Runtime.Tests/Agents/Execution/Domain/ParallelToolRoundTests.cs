using System.Collections.Concurrent;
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
/// The tool calls the model asks for in one round: the leading read-only calls run together, up to the parallel limit; a call that writes
/// (or needs a decision, or costs money) and everything after it runs in order. Events and results keep the order the model asked, whatever
/// order the calls finish in.
/// </summary>
public sealed class ParallelToolRoundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records when each call starts and ends, and holds a call until the test lets it finish.</summary>
    private sealed class GatedInvoker : IToolInvoker
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new();

        public ConcurrentQueue<string> Log { get; } = new();

        private TaskCompletionSource Gate(string id) => _gates.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private TaskCompletionSource Started(string id) => _started.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Release(string id) => Gate(id).TrySetResult();

        public Task WaitStartedAsync(string id) => Started(id).Task.WaitAsync(TimeSpan.FromSeconds(10));

        public async ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Log.Enqueue("start:" + context.ToolUseId);
            Started(context.ToolUseId).TrySetResult();
            await Gate(context.ToolUseId).Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Log.Enqueue("end:" + context.ToolUseId);
            return new ToolInvocationResult(context.ToolUseId, "result-" + context.ToolUseId);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Calls(params (string Id, string Tool)[] calls)
    {
        var update = new ChatResponseUpdate();
        foreach (var (id, tool) in calls)
        {
            update.Contents.Add(new FunctionCallContent(id, tool));
        }

        yield return update;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private static (InMemoryAgentRuntime Runtime, AgentDefinition Agent, GatedInvoker Invoker, List<IEnumerable<ChatMessage>> Requests) Create(
        (string Id, string Tool)[] calls, int parallelism = 4)
    {
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new("read_a", "reads", []),
                new("read_b", "reads", []),
                new("read_c", "reads", []),
                new("write_x", "writes", []) { Risk = ToolRisk.Write }
            }
        };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var scripted = new Queue<IAsyncEnumerable<ChatResponseUpdate>>([Calls(calls), Reply("done")]);
        var requests = new List<IEnumerable<ChatMessage>>();
        var mock = new Mock<IChatClient>();
        mock.Setup(client => client.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                requests.Add(messages.ToList());
                return scripted.Dequeue();
            });
        var invoker = new GatedInvoker();
        var chatStore = new InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            toolInvoker: invoker,
            runStore: new InMemoryRunStore(),
            runEventBus: new InMemoryRunEventBus(),
            sessionStore: chatStore,
            messageStore: chatStore,
            runtimeLimits: RuntimeLimits.Default with { MaxParallelToolCalls = parallelism });
        return (runtime, agent, invoker, requests);
    }

    private static Task<List<AgentRunEvent>> RunAsync(InMemoryAgentRuntime runtime, AgentDefinition agent)
        => runtime.RunAsync(
                new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() },
                cancellationToken: Ct)
            .ToListAsync(Ct)
            .AsTask();

    private static string[] CompletedCalls(IEnumerable<AgentRunEvent> events)
        => events
            .Where(@event => @event.Type == AgentRunEventType.ToolCallCompleted)
            .Select(@event => System.Text.Json.JsonSerializer.SerializeToElement(@event.Data).GetProperty("toolCallId").GetString()!)
            .ToArray();

    [Fact]
    public async Task TwoReadOnlyCallsRunTogether_AndTheirEventsAndResultsKeepTheOrderTheModelAsked()
    {
        var (runtime, agent, invoker, requests) = Create([("c1", "read_a"), ("c2", "read_b")]);

        var run = RunAsync(runtime, agent);
        // Both are running before either ends: with one after the other, c2 could not start while c1 waits for its gate.
        await invoker.WaitStartedAsync("c2");
        await invoker.WaitStartedAsync("c1");
        invoker.Release("c2");
        await Task.Delay(50, Ct);
        invoker.Release("c1");
        var events = await run;

        Assert.Equal(["c1", "c2"], CompletedCalls(events));
        var toolMessage = requests[1].Last(message => message.Role == ChatRole.Tool);
        Assert.Equal(["c1", "c2"], toolMessage.Contents.OfType<FunctionResultContent>().Select(result => result.CallId).ToArray());
        Assert.Equal(["result-c1", "result-c2"], toolMessage.Contents.OfType<FunctionResultContent>().Select(result => result.Result?.ToString()).ToArray());
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
    }

    [Fact]
    public async Task ACallThatWritesEndsTheGroup_TheReadAfterItWaitsForTheWrite()
    {
        var (runtime, agent, invoker, _) = Create([("c1", "read_a"), ("c2", "write_x"), ("c3", "read_b")]);

        var run = RunAsync(runtime, agent);
        await invoker.WaitStartedAsync("c1");
        invoker.Release("c1");
        await invoker.WaitStartedAsync("c2");
        await Task.Delay(100, Ct);
        Assert.DoesNotContain("start:c3", invoker.Log);
        invoker.Release("c2");
        await invoker.WaitStartedAsync("c3");
        invoker.Release("c3");
        var events = await run;

        Assert.Equal(["c1", "c2", "c3"], CompletedCalls(events));
        Assert.True(Array.IndexOf(invoker.Log.ToArray(), "end:c2") < Array.IndexOf(invoker.Log.ToArray(), "start:c3"));
    }

    [Fact]
    public async Task WithAParallelLimitOfOne_TheCallsRunOneAfterTheOther()
    {
        var (runtime, agent, invoker, _) = Create([("c1", "read_a"), ("c2", "read_b")], parallelism: 1);

        var run = RunAsync(runtime, agent);
        await invoker.WaitStartedAsync("c1");
        await Task.Delay(100, Ct);
        Assert.DoesNotContain("start:c2", invoker.Log);
        invoker.Release("c1");
        await invoker.WaitStartedAsync("c2");
        invoker.Release("c2");
        var events = await run;

        Assert.Equal(["c1", "c2"], CompletedCalls(events));
    }

    [Fact]
    public async Task MoreReadsThanTheLimit_NeverRunMoreThanTheLimitAtOnce()
    {
        var (runtime, agent, invoker, _) = Create([("c1", "read_a"), ("c2", "read_b"), ("c3", "read_c")], parallelism: 2);

        var run = RunAsync(runtime, agent);
        await invoker.WaitStartedAsync("c1");
        await invoker.WaitStartedAsync("c2");
        await Task.Delay(100, Ct);
        Assert.DoesNotContain("start:c3", invoker.Log);
        invoker.Release("c1");
        await invoker.WaitStartedAsync("c3");
        invoker.Release("c2");
        invoker.Release("c3");
        var events = await run;

        Assert.Equal(["c1", "c2", "c3"], CompletedCalls(events));
    }
}
