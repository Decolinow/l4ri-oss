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
public class ToolPlanExecutionBenchmarks
{
    private InMemoryAgentRuntime _runtime = null!;
    private AgentRunRequest _request = null!;

    [GlobalSetup]
    public void Setup()
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("echo-agent", "tool echo agent");
        registry.RegisterAsync(agent).AsTask().Wait();

        var toolRegistry = new InMemoryToolRegistry();
        toolRegistry.RegisterAsync(new EchoTool(), moduleName: "echo").AsTask().Wait();

        var chatClient = new EchoChatClient();
        var clientProvider = new DefaultChatClientProvider(chatClient);

        _runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: clientProvider,
            toolRegistry: toolRegistry);

        _request = new AgentRunRequest(agent.Id, "say hello")
        {
            TenantId = "tenant-1",
            UserId = "user-1",
            SessionId = "session-1",
            RunId = AgentRunId.Create().Value
        };
    }

    [Benchmark(Baseline = true)]
    public async Task RunAsync_Basic()
    {
        await foreach (var _ in _runtime.RunAsync(_request))
        {
        }
    }

    public sealed class EchoTool
    {
        [Description("Echoes the input back")]
        [LariTool("echo")]
        public string Echo([Description("The text to echo")] string input)
            => input;
    }

    private sealed class EchoChatClient : IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "echo result")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "echo result");
            await Task.Yield();
        }
    }
}
