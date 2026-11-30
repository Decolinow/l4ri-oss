using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class FullRunLoopBenchmarks
{
    private InMemoryAgentRuntime _runtimeNoTools = null!;
    private InMemoryAgentRuntime _runtimeOneTool = null!;
    private InMemoryAgentRuntime _runtimeThreeTools = null!;
    private AgentRunRequest _request = null!;

    [GlobalSetup]
    public void Setup()
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("echo-agent", "echo agent");
        registry.RegisterAsync(agent).AsTask().Wait();

        var toolRegistry = new InMemoryToolRegistry();
        toolRegistry.RegisterAsync(new EchoTool(), moduleName: "echo").AsTask().Wait();

        _request = new AgentRunRequest(agent.Id, "say hello")
        {
            TenantId = "tenant-1",
            UserId = "user-1",
            SessionId = "session-1",
            RunId = AgentRunId.Create().Value
        };

        // 0 tool calls: plain echo client
        var noToolClient = new ToolCallingChatClient(0);
        var noToolProvider = new DefaultChatClientProvider(noToolClient);
        _runtimeNoTools = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: noToolProvider,
            toolRegistry: toolRegistry);

        // 1 tool call
        var oneToolClient = new ToolCallingChatClient(1);
        var oneToolProvider = new DefaultChatClientProvider(oneToolClient);
        _runtimeOneTool = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: oneToolProvider,
            toolRegistry: toolRegistry);

        // 3 tool calls
        var threeToolClient = new ToolCallingChatClient(3);
        var threeToolProvider = new DefaultChatClientProvider(threeToolClient);
        _runtimeThreeTools = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: threeToolProvider,
            toolRegistry: toolRegistry);
    }

    [Benchmark(Baseline = true)]
    public async Task RunAsync_NoToolCalls()
    {
        await foreach (var _ in _runtimeNoTools.RunAsync(_request)) { }
    }

    [Benchmark]
    public async Task RunAsync_SingleToolCall()
    {
        await foreach (var _ in _runtimeOneTool.RunAsync(_request)) { }
    }

    [Benchmark]
    public async Task RunAsync_MultipleToolCalls()
    {
        await foreach (var _ in _runtimeThreeTools.RunAsync(_request)) { }
    }

    public sealed class EchoTool
    {
        [Description("Echoes the input back")]
        [LariTool("echo")]
        public string Echo([Description("The text to echo")] string input)
            => input;
    }

    private sealed class ToolCallingChatClient : IChatClient
    {
        private readonly int _toolCallCount;

        public ToolCallingChatClient(int toolCallCount) => _toolCallCount = toolCallCount;

        public void Dispose() { }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (messages.Any(m => m.Role == ChatRole.Tool))
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "final result")));
            }

            if (_toolCallCount == 0)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
            }

            var contents = new List<AIContent>();
            for (var i = 0; i < _toolCallCount; i++)
            {
                contents.Add(new FunctionCallContent($"call-{i}", "Echo", new Dictionary<string, object?> { ["input"] = "hello" }));
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var msgList = messages.ToList();
            if (msgList.Any(m => m.Role == ChatRole.Tool))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "final result");
                yield break;
            }

            if (_toolCallCount == 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
                yield break;
            }

            for (var i = 0; i < _toolCallCount; i++)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    new List<AIContent> { new FunctionCallContent($"call-{i}", "Echo", new Dictionary<string, object?> { ["input"] = "hello" }) });
            }

            await Task.Yield();
        }
    }
}
