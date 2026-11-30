using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A model stream that fails or is cancelled after the provider reported usage still bills that usage: the
/// provider charged for it whether or not the run finished. The row is marked partial (a lower bound).
/// </summary>
public sealed class AgentRuntimePartialUsageTests
{
    [Fact]
    public async Task RunAsync_WhenTheStreamFailsAfterUsage_RecordsOnePartialLedgerRowAndUpdatesTheSession()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (runtime, agent, ledger, sessionStore, sessionId) = await Create(FailingStreamWithPartialUsage());

        IReadOnlyList<AgentRunEvent> events = [];
        try
        {
            events = await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1", SessionId = sessionId.ToString() },
                    cancellationToken: cancellationToken)
                .ToListAsync(cancellationToken: cancellationToken);
        }
        catch (LariException)
        {
            // The runtime may surface the provider failure or end the run as failed; the usage is billed either way.
        }

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken));
        Assert.True(record.IsPartial);
        Assert.Equal(25, record.InputTokens);
        Assert.Equal(1, record.OutputTokens);
        Assert.Equal(100, record.CacheReadTokens);
        Assert.Equal(EmbeddingUsagePurpose.ChatCompletion, record.Purpose);
        Assert.Equal("model-alpha", record.Model);
        if (events.Count > 0)
            Assert.Contains(events, e => e.Type == AgentRunEventType.UsageRecorded && e.Message.Contains("Partial"));

        ChatSession? session = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            session = await sessionStore.GetAsync(sessionId, "tenant-1", cancellationToken);
            if (session!.TotalUsage.InputTokens > 0) break;
            await Task.Delay(50, cancellationToken);
        }
        Assert.Equal(25, session!.TotalUsage.InputTokens);
    }

    [Fact]
    public async Task RunAsync_WhenTheRunIsCancelledAfterUsage_StillRecordsThePartialRow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var (runtime, agent, ledger, _, _) = await Create(CancellingStreamWithPartialUsage(cts));

        try
        {
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                    cancellationToken: cts.Token)
                .ToListAsync(cancellationToken: CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The cancellation may surface; the usage the provider reported before it is billed anyway.
        }

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken));
        Assert.True(record.IsPartial);
        Assert.Equal(25, record.InputTokens);
    }

    [Fact]
    public async Task RunAsync_ACompletedCall_IsNotMarkedPartial()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (runtime, agent, ledger, _, _) = await Create(CompleteStream());

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.False(Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken)).IsPartial);
    }

    private static async Task<(InMemoryAgentRuntime Runtime, AgentDefinition Agent, InMemoryEmbeddingUsageStore Ledger, InMemoryChatStore Sessions, Guid SessionId)>
        Create(IAsyncEnumerable<ChatResponseUpdate> stream)
    {
        var sessionStore = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);

        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => stream);
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            sessionStore: sessionStore,
            ledgerWriter: UsageLedgerWriter.Over(ledger));
        return (runtime, agent, ledger, sessionStore, sessionId);
    }

    private static UsageContent PartialUsage()
        => new(new UsageDetails { InputTokenCount = 25, OutputTokenCount = 1, CachedInputTokenCount = 100 })
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.usage.partial"] = true }
        };

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingStreamWithPartialUsage()
    {
        yield return new ChatResponseUpdate { ModelId = "model-alpha", Contents = { new TextContent("Hello") } };
        yield return new ChatResponseUpdate { Contents = { PartialUsage() } };
        await Task.Yield();
        throw new LariException(LariErrorCategory.ModelUnavailable, "overloaded");
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CancellingStreamWithPartialUsage(CancellationTokenSource cts)
    {
        yield return new ChatResponseUpdate { ModelId = "model-alpha", Contents = { new TextContent("Hello") } };
        cts.Cancel();
        yield return new ChatResponseUpdate { Contents = { PartialUsage() } };
        await Task.Yield();
        throw new OperationCanceledException(cts.Token);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CompleteStream()
    {
        yield return new ChatResponseUpdate { ModelId = "model-alpha", Contents = { new TextContent("Hello") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 30, OutputTokenCount = 20 }) } };
        await Task.Yield();
    }
}
