using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.Infrastructure.InMemory;

/// <summary>
/// session usage/cost commits used to be a
/// read-modify-write (Get, add in memory, full-document Upsert) — concurrent
/// commits to the same session could lose one side's update. These tests pin
/// <see cref="InMemoryChatStore.IncrementUsageAsync"/>'s atomic accumulation,
/// including under real concurrency (<see cref="Task.WhenAll"/>), which the old
/// read-modify-write pattern could not survive without external locking.
/// </summary>
public sealed class InMemoryChatStoreUsageTests
{
    [Fact]
    public async Task IncrementUsageAsync_SingleCall_AccumulatesTotalsAndModelBreakdown()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        var updated = await store.IncrementUsageAsync(
            sessionId, "tenant-1", "openai", "gpt-5", new TokenUsage(10, 5), 0.01m, "USD",
            TestContext.Current.CancellationToken);

        Assert.NotNull(updated);
        Assert.Equal(15, updated!.TotalUsage.TotalTokens);
        Assert.Equal(0.01m, updated.TotalCost);
        var modelUsage = Assert.Single(updated.ModelUsage);
        Assert.Equal("openai|gpt-5", modelUsage.Key);
        Assert.Equal(15, modelUsage.Value.Tokens.TotalTokens);
    }

    [Fact]
    public async Task IncrementUsageAsync_NonExistentSession_ReturnsNull()
    {
        var store = new InMemoryChatStore();

        var updated = await store.IncrementUsageAsync(
            Guid.NewGuid(), "tenant-1", "openai", "gpt-5", new TokenUsage(10, 5), 0.01m, "USD",
            TestContext.Current.CancellationToken);

        Assert.Null(updated);
    }

    [Fact]
    public async Task IncrementUsageAsync_NegatedDelta_ReversesThePreviousCommit()
    {
        // The budget-breach compensation path in InMemoryAgentRuntime applies
        // the increment optimistically, then reverses it with a negated delta
        // if the budget check rejects it — this must round-trip back to zero.
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        var usage = new TokenUsage(10, 5);

        await store.IncrementUsageAsync(sessionId, "tenant-1", "openai", "gpt-5", usage, 0.01m, "USD", TestContext.Current.CancellationToken);
        var reversed = await store.IncrementUsageAsync(
            sessionId, "tenant-1", "openai", "gpt-5",
            new TokenUsage(-usage.InputTokens, -usage.OutputTokens), -0.01m, currency: null,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, reversed!.TotalUsage.TotalTokens);
        Assert.Equal(0m, reversed.TotalCost);
    }

    [Fact]
    public async Task IncrementUsageAsync_ConcurrentCallsOnSameSession_LosesNoUpdates()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        const int concurrentCommits = 50;
        var tasks = Enumerable.Range(0, concurrentCommits)
            .Select(_ => store.IncrementUsageAsync(
                sessionId, "tenant-1", "openai", "gpt-5", new TokenUsage(1, 1), 0.001m, "USD",
                TestContext.Current.CancellationToken).AsTask());

        await Task.WhenAll(tasks);

        var final = await store.GetAsync(sessionId, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(concurrentCommits * 2, final!.TotalUsage.TotalTokens);
        Assert.Equal(concurrentCommits * 0.001m, final.TotalCost);
    }
}
