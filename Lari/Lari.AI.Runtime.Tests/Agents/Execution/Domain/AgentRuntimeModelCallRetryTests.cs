using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The common retry policy: an unavailable provider is called again on the same model before any reserve model, and only when asked for.</summary>
public sealed class AgentRuntimeModelCallRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ATransientFailureIsRepeatedOnTheSameModelWhenRetriesAreConfigured()
    {
        var client = new Flaky(failures: 2, new LariException(LariErrorCategory.RateLimited, "429"));

        var events = await RunAsync(client, retries: 2);

        Assert.Equal(3, client.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RetriesAreOffByDefault()
    {
        var client = new Flaky(failures: 1, new LariException(LariErrorCategory.RateLimited, "429"));

        var events = await RunAsync(client, retries: 0);

        Assert.Equal(1, client.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
    }

    [Fact]
    public async Task TheRetriesStopAtTheConfiguredCount()
    {
        var client = new Flaky(failures: 10, new LariException(LariErrorCategory.ModelUnavailable, "down"));

        var events = await RunAsync(client, retries: 2);

        Assert.Equal(3, client.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
    }

    [Fact]
    public async Task ARefusalOfTheRequestIsNeverRepeated()
    {
        var client = new Flaky(failures: 5, new LariException(LariErrorCategory.InvalidRequest, "bad"));

        await RunAsync(client, retries: 3);

        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public void TheDelayDoublesAndIsCapped()
    {
        var baseDelay = TimeSpan.FromSeconds(1);

        Assert.Equal(TimeSpan.FromSeconds(1), ModelCallRetryPolicy.DelayBefore(1, baseDelay));
        Assert.Equal(TimeSpan.FromSeconds(4), ModelCallRetryPolicy.DelayBefore(3, baseDelay));
        Assert.Equal(TimeSpan.FromSeconds(30), ModelCallRetryPolicy.DelayBefore(12, baseDelay));
        Assert.Equal(TimeSpan.Zero, ModelCallRetryPolicy.DelayBefore(2, TimeSpan.Zero));
    }

    [Fact]
    public void ARetryAfterLongerThanTheBackoffIsObeyed_AndJitterOnlyAddsToTheWait()
    {
        var baseDelay = TimeSpan.FromSeconds(1);

        Assert.Equal(TimeSpan.FromSeconds(10), ModelCallRetryPolicy.DelayBefore(1, baseDelay, TimeSpan.FromSeconds(10), jitter: 0));
        Assert.Equal(TimeSpan.FromSeconds(4), ModelCallRetryPolicy.DelayBefore(3, baseDelay, TimeSpan.FromSeconds(2), jitter: 0));
        Assert.Equal(TimeSpan.FromSeconds(12.5), ModelCallRetryPolicy.DelayBefore(1, baseDelay, TimeSpan.FromSeconds(10), jitter: 1));
        Assert.Equal(TimeSpan.FromSeconds(1.125), ModelCallRetryPolicy.DelayBefore(1, baseDelay, retryAfter: null, jitter: 0.5));
        Assert.Equal(TimeSpan.Zero, ModelCallRetryPolicy.DelayBefore(1, TimeSpan.Zero, retryAfter: null, jitter: 1));
    }

    [Fact]
    public void ARetryAfterBeyondTheCapIsNotWorthWaitingFor()
    {
        var short_ = new LariException(LariErrorCategory.RateLimited, "429") { RetryAfter = TimeSpan.FromSeconds(30) };
        var long_ = new LariException(LariErrorCategory.RateLimited, "429") { RetryAfter = TimeSpan.FromMinutes(10) };

        Assert.True(ModelCallRetryPolicy.IsWorthWaitingFor(short_));
        Assert.False(ModelCallRetryPolicy.IsWorthWaitingFor(new InvalidOperationException("wrapped", long_)));
        Assert.True(ModelCallRetryPolicy.IsWorthWaitingFor(new TimeoutException()));
    }

    [Fact]
    public async Task ARetryAfterBeyondTheCapGoesStraightToTheFailureWithoutRepeating()
    {
        var client = new Flaky(failures: 5, new LariException(LariErrorCategory.RateLimited, "429") { RetryAfter = TimeSpan.FromMinutes(10) });

        await RunAsync(client, retries: 3);

        Assert.Equal(1, client.Calls);
    }

    private static async Task<List<AgentRunEvent>> RunAsync(IChatClient client, int retries)
    {
        var sessionStore = new InMemoryChatStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("RetryAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: Ct);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client),
            sessionStore: sessionStore,
            runtimeLimits: new RuntimeLimits { ModelCallRetries = retries, ModelCallRetryDelay = TimeSpan.Zero });
        return await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { SessionId = sessionId.ToString(), TenantId = "tenant-1" },
                cancellationToken: Ct)
            .ToListAsync(cancellationToken: Ct);
    }

    private sealed class Flaky(int failures, Exception failure) : IChatClient
    {
        public int Calls { get; private set; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.Yield();
            if (Calls <= failures)
            {
                throw failure;
            }

            yield return new ChatResponseUpdate { Contents = { new TextContent("answer") } };
            yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 }) } };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("p", new Uri("https://example.invalid"), "m") : null;

        public void Dispose() { }
    }
}
