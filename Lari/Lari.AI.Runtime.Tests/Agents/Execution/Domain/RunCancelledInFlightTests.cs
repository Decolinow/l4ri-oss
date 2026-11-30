using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A person cancels a run while the model call is still in flight (<c>POST /api/lari/runs/{id}/cancel</c>): the run ends
/// <c>Cancelled</c> with a <c>RunCancelled</c> event and never <c>RunFailed</c> ("The operation was canceled."). A stop that
/// the person did not ask for keeps its documented meaning: the run time limit is <c>TimedOut</c>.
/// </summary>
public sealed class RunCancelledInFlightTests
{
    /// <summary>A model call that blocks until its token is cancelled, then throws like an HTTP provider does.</summary>
    private sealed class BlockingChatClient : IChatClient
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<CancellationToken, Exception> _failureOnCancel;

        public BlockingChatClient(Func<CancellationToken, Exception>? failureOnCancel = null)
            => _failureOnCancel = failureOnCancel ?? (token => new OperationCanceledException("The operation was canceled.", token));

        public Task Started => _started.Task;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw _failureOnCancel(cancellationToken);
            }

            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static (InMemoryAgentRuntime Runtime, InMemoryRunStore RunStore, AgentDefinition Agent) Create(
        BlockingChatClient client, RuntimeLimits? limits = null)
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(client),
            runStore: runStore,
            runEventBus: new InMemoryRunEventBus(),
            runtimeLimits: limits);
        return (runtime, runStore, agent);
    }

    public static TheoryData<string> Failures => new() { "plain", "wrapped", "timeout" };

    private static Func<CancellationToken, Exception>? FailureFor(string kind) => kind switch
    {
        // What an HttpClient based provider throws, and what a provider that wraps the cancellation (or reports it as a timeout) throws.
        "wrapped" => token => new InvalidOperationException("The operation was canceled.", new OperationCanceledException(token)),
        "timeout" => _ => new TimeoutException("The operation was canceled."),
        _ => null
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task CancelledWhileTheModelCallIsInFlight_EndsAsRunCancelled_NotRunFailed(string failure)
    {
        var client = new BlockingChatClient(FailureFor(failure));
        var (runtime, runStore, agent) = Create(client);
        using var cancel = new CancellationTokenSource();
        var events = new List<AgentRunEvent>();
        var consume = Task.Run(async () =>
        {
            await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = string.Empty }, cancel.Token))
            {
                events.Add(evt);
            }
        }, TestContext.Current.CancellationToken);

        await client.Started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await consume.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Single(events, e => e.Type == AgentRunEventType.RunCancelled);
        Assert.DoesNotContain(events, e => e.Type is AgentRunEventType.RunFailed or AgentRunEventType.RunCompleted or AgentRunEventType.BudgetExceeded);
        Assert.Equal(AgentRunEventType.RunCancelled, events[^1].Type);
        var run = await runStore.GetAsync(events[0].RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Cancelled, run!.State);
    }

    [Fact]
    public async Task CancelledThroughTheCancellationStore_EndsAsRunCancelled_AndClearsTheRequest()
    {
        var client = new BlockingChatClient();
        var (runtime, runStore, agent) = Create(client);
        var cancellationStore = new InMemoryRunCancellationStore();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Created, "Hello", string.Empty, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        var orchestrator = new SingleNodeAgentRunOrchestrator(
            runtime, runStore, cancellationStore: cancellationStore, cancellationPollInterval: TimeSpan.FromMilliseconds(20));

        var events = new List<AgentRunEvent>();
        var consume = Task.Run(async () =>
        {
            await foreach (var evt in orchestrator.ProcessRunAsync(runId, string.Empty, TestContext.Current.CancellationToken))
            {
                events.Add(evt);
            }
        }, TestContext.Current.CancellationToken);

        await client.Started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await cancellationStore.RequestCancellationAsync(runId, TestContext.Current.CancellationToken);
        await consume.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCancelled);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal(AgentRunState.Cancelled, (await runStore.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.State);
        Assert.False(await cancellationStore.IsCancellationRequestedAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheRunTimeLimit_StillEndsAsTimedOut_NotCancelled()
    {
        var client = new BlockingChatClient();
        var (runtime, runStore, agent) = Create(
            client, RuntimeLimits.Default with { MaxExecutionDuration = TimeSpan.FromMilliseconds(300) });

        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCancelled);
        Assert.Equal(AgentRunState.TimedOut, (await runStore.GetAsync(events[0].RunId, string.Empty, TestContext.Current.CancellationToken))!.State);
    }
}
