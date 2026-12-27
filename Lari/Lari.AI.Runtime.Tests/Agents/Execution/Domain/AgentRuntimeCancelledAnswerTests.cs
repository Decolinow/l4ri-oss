using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>What a cancelled answer leaves behind, whichever way the adapter ends its stream.</summary>
public sealed class AgentRuntimeCancelledAnswerTests
{
    private const string Tenant = "tenant-1";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePartialAnswerIsKept_WhetherTheStreamThrowsOrJustStops(bool throws)
    {
        using var cancel = new CancellationTokenSource();
        var (runtime, agent, store, session) = await CreateAsync(token => Stream(cancel, "Partial answer", throws, token));

        var events = await RunAsync(runtime, agent, session, cancel);

        var assistant = Assert.Single(await HistoryAsync(store, session), message => message.Role == ChatRole.Assistant);
        Assert.Equal("Partial answer", assistant.Content);
        Assert.DoesNotContain(events, evt => evt.Type == AgentRunEventType.RunFailed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancellationBeforeAnythingWasSaidLeavesNoAssistantMessage(bool throws)
    {
        using var cancel = new CancellationTokenSource();
        var (runtime, agent, store, session) = await CreateAsync(token => Stream(cancel, string.Empty, throws, token));

        await RunAsync(runtime, agent, session, cancel);

        Assert.DoesNotContain(await HistoryAsync(store, session), message => message.Role == ChatRole.Assistant);
    }

    [Fact]
    public async Task APartialReportCountsTheTextThatArrived()
    {
        using var cancel = new CancellationTokenSource();
        var answer = new string('x', 4_000);
        var (runtime, agent, _, session) = await CreateAsync(_ => ReportsOneOutputToken(cancel, answer));

        var events = await RunAsync(runtime, agent, session, cancel);

        var usage = Assert.IsType<LariUsageRecorded>(Assert.Single(events, evt => evt.Type == AgentRunEventType.UsageRecorded).Data);
        Assert.Equal(500, usage.Tokens.InputTokens);
        Assert.InRange(usage.Tokens.OutputTokens, 900, 1_100);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(
        CancellationTokenSource cancel, string text, bool throws,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (text.Length > 0)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        await cancel.CancelAsync();
        if (throws)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ReportsOneOutputToken(CancellationTokenSource cancel, string text)
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        await cancel.CancelAsync();
        var update = new ChatResponseUpdate { Role = ChatRole.Assistant };
        update.Contents.Add(new UsageContent(new UsageDetails { InputTokenCount = 500, OutputTokenCount = 1 })
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.usage.partial"] = true }
        });
        yield return update;
    }

    private static async Task<(InMemoryAgentRuntime, AgentDefinition, InMemoryChatStore, Guid)> CreateAsync(
        Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> answer)
    {
        var agent = AgentDefinitions.CreateDefault("Talker", "Talks.", "You talk.");
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var store = new InMemoryChatStore();
        var session = Guid.NewGuid();
        await store.UpsertAsync(
            new ChatSession(session, agent.Id.Value.ToString(), DateTimeOffset.UtcNow) { TenantId = Tenant },
            TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(new StreamingClient(answer)),
            messageStore: store,
            runStore: new InMemoryRunStore());
        return (runtime, agent, store, session);
    }

    private static async Task<List<AgentRunEvent>> RunAsync(
        InMemoryAgentRuntime runtime, AgentDefinition agent, Guid session, CancellationTokenSource cancel)
    {
        var events = new List<AgentRunEvent>();
        try
        {
            await foreach (var evt in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = Tenant, UserId = "user-1", SessionId = session.ToString() },
                cancel.Token))
            {
                events.Add(evt);
            }
        }
        catch (OperationCanceledException)
        {
            // The caller cancelled; what the run already did stays.
        }

        return events;
    }

    private static async Task<IReadOnlyList<ChatMessageRecord>> HistoryAsync(InMemoryChatStore store, Guid session)
        => await store.GetHistoryAsync(session, Tenant, 100, TestContext.Current.CancellationToken);

    private sealed class StreamingClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> answer) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => answer(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
