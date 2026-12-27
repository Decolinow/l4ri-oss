using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The answer of a delegated agent is bounded like any tool output before it reaches the parent's context.</summary>
public sealed class DelegationAnswerLimitTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "lari-delegation-" + Guid.NewGuid().ToString("N"));

    public DelegationAnswerLimitTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private sealed class ScriptedClient(string childAnswer) : IChatClient
    {
        private int _calls;

        public List<ChatMessage> ParentSecondRequest { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                var message = new ChatMessage(ChatRole.Assistant, (string?)null);
                message.Contents.Add(new FunctionCallContent("call_1", "delegate_to_specialist", new Dictionary<string, object?> { ["task"] = "Write the report." }));
                foreach (var update in new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls }.ToChatResponseUpdates()) yield return update;
                yield break;
            }

            if (call == 2)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, childAnswer);
                yield break;
            }

            ParentSecondRequest.AddRange(messages);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private async Task<string?> ParentSeesAsync(string childAnswer)
    {
        var child = AgentDefinitions.CreateDefault("Specialist", "Writes reports.");
        var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", delegationTargets: [child.Id]);
        var registry = new InMemoryAgentRegistry();
        registry.Register(parent);
        registry.Register(child);
        var client = new ScriptedClient(childAnswer);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client),
            toolOutputMaterializer: new DefaultToolOutputMaterializer(_folder));

        await runtime.RunAsync(new AgentRunRequest(parent.Id, "Go.") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        return client.ParentSecondRequest
            .SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .SingleOrDefault(result => result.CallId == "call_1")
            ?.Result?.ToString();
    }

    [Fact]
    public async Task AShortChildAnswerReachesTheParentUnchanged()
        => Assert.Equal("The report says X.", await ParentSeesAsync("The report says X."));

    [Fact]
    public async Task ALongMultiLineChildAnswerIsSavedToAFileAndTheParentGetsAPointer()
    {
        var seen = await ParentSeesAsync(string.Join('\n', Enumerable.Range(0, 3_000).Select(line => $"line {line} of the report")));

        Assert.NotNull(seen);
        Assert.Contains("was saved to", seen, StringComparison.Ordinal);
        Assert.True(seen!.Length < 1_000, $"the parent received {seen.Length} characters");
        Assert.NotEmpty(Directory.GetFiles(_folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ALongSingleLineChildAnswerIsCutToTheToolOutputLimit()
    {
        var seen = await ParentSeesAsync(new string('x', 40_000));

        Assert.NotNull(seen);
        Assert.True(seen!.Length < 40_000, $"the parent received {seen.Length} characters");
    }
}
