using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Providers.Recording;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Microsoft.Extensions.AI;
using Xunit;
using ScriptedClient = Lari.AI.Runtime.Tests.Agents.Execution.Faults.ScriptedChatClient;

namespace Lari.AI.Runtime.Tests.Providers.Recording;

public sealed class RecordReplayTests : IDisposable
{
    private const string Secret = "sk-abcdefghijklmnopqrstuvwxyz123456";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lari-recording-{Guid.NewGuid():N}.jsonl");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public async Task RunWithToolAndApproval_IsRecordedAndReplayed()
    {
        var scripted = new ScriptedClient(
        [
            ScriptedTurn.Calls(("SecretTool", "call-1", new Dictionary<string, object?> { ["city"] = "Porto" })),
            ScriptedTurn.Text("Done.")
        ]);

        var recorded = await RunAsync(new RecordingChatClient(scripted, _path));

        var replay = new ReplayChatClient(_path);
        var replayed = await RunAsync(replay);

        Assert.Equal(AgentRunState.Completed, recorded.State);
        Assert.Equal(AgentRunState.Completed, replayed.State);
        Assert.Equal(1, replayed.ToolCalls);
        Assert.Equal(0, replay.RemainingCalls);
        Assert.Empty(replay.Divergences);
    }

    [Fact]
    public async Task Recording_MasksSecrets_IncludingOneSplitAcrossDeltas()
    {
        var inner = new SplitClient($"The key is {Secret[..10]}", Secret[10..]);
        var options = new ChatRecordingOptions { KnownSecrets = { "hunter2-internal" } };
        using var recorder = new RecordingChatClient(inner, _path, options);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Authorization: Bearer abc.def.ghi123 and hunter2-internal"),
            new(ChatRole.Assistant,
                [new FunctionCallContent("c1", "login", new Dictionary<string, object?> { ["password"] = "p4ssw0rd!" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "{\"access_token\":\"tok-99887766\"}")])
        ];

        await foreach (var _ in recorder.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var file = await File.ReadAllTextAsync(_path, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Secret, file, StringComparison.Ordinal);
        Assert.DoesNotContain("abc.def.ghi123", file, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2-internal", file, StringComparison.Ordinal);
        Assert.DoesNotContain("p4ssw0rd!", file, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-99887766", file, StringComparison.Ordinal);
        Assert.Contains("[redacted]", file, StringComparison.Ordinal);

        var replay = new ReplayChatClient(_path, options);
        await replay.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(replay.Divergences);
    }

    [Fact]
    public async Task StrictReplay_RefusesADifferentRequest()
    {
        using var recorder = new RecordingChatClient(new SplitClient("Hi"), _path);
        await foreach (var _ in recorder.GetStreamingResponseAsync(
            [new(ChatRole.User, "Hello")], cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        using var replay = new ReplayChatClient(_path) { Strict = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => replay.GetResponseAsync(
            [new(ChatRole.User, "Bye")], cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replay_ReportsDivergence_AndFailsWhenExhausted()
    {
        using var recorder = new RecordingChatClient(new SplitClient("Hi"), _path);
        await foreach (var _ in recorder.GetStreamingResponseAsync(
            [new(ChatRole.User, "Hello")], cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var replay = new ReplayChatClient(_path);

        var response = await replay.GetResponseAsync([new(ChatRole.User, "Bye")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Hi", response.Text);
        Assert.Contains("message 0", Assert.Single(replay.Divergences), StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => replay.GetResponseAsync([new(ChatRole.User, "Again")], cancellationToken: TestContext.Current.CancellationToken));
    }

    private static async Task<(AgentRunState State, int ToolCalls)> RunAsync(IChatClient client)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("RecordedAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("SecretTool", "Needs approval", []) { RequiresApproval = true } }
        };
        registry.Register(agent);
        var invoker = new CountingInvoker();
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client),
            toolInvoker: invoker,
            runStore: runStore,
            runEventBus: new RecordingRunEventBus(),
            runStepIdempotencyStore: new InMemoryRunStepIdempotencyStore());
        var runId = AgentRunId.Create();
        var request = new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty, RunId = runId.Value };

        await foreach (var _ in runtime.RunAsync(request, TestContext.Current.CancellationToken))
        {
        }

        Assert.Empty(invoker.Invoked);
        await runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: TestContext.Current.CancellationToken);
        await foreach (var _ in runtime.ResumeAsync(runId, string.Empty, TestContext.Current.CancellationToken))
        {
        }

        var run = await runStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken);
        return (run!.State, invoker.Invoked.Count);
    }

    private sealed class SplitClient(params string[] deltas) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var delta in deltas)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, delta) { MessageId = "m1" };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
