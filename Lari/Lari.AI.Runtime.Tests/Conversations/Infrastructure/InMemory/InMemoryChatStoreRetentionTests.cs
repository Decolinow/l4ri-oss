using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.Infrastructure.InMemory;

public class InMemoryChatStoreRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UpsertAsync_EvictsOldestSessionsAboveCap()
    {
        var store = new InMemoryChatStore(new InMemoryChatStoreOptions { MaxSessions = 3 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessions = Enumerable.Range(0, 5)
            .Select(index => new ChatSession(Guid.NewGuid(), "tenant-1", Now.AddMinutes(index)))
            .ToArray();

        foreach (var session in sessions)
        {
            await store.UpsertAsync(session, cancellationToken);
        }

        Assert.Equal(3, store.SessionCountForTests);
        Assert.Null(await store.GetAsync(sessions[0].Id, "tenant-1", cancellationToken));
        Assert.Null(await store.GetAsync(sessions[1].Id, "tenant-1", cancellationToken));
        Assert.NotNull(await store.GetAsync(sessions[2].Id, "tenant-1", cancellationToken));
        Assert.NotNull(await store.GetAsync(sessions[4].Id, "tenant-1", cancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_EvictingASessionAlsoDropsItsMessages()
    {
        var store = new InMemoryChatStore(new InMemoryChatStoreOptions { MaxSessions = 1 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var first = new ChatSession(Guid.NewGuid(), "tenant-1", Now);
        await store.UpsertAsync(first, cancellationToken);
        await store.AddAsync(Message(first.Id, Now), cancellationToken);

        var second = new ChatSession(Guid.NewGuid(), "tenant-1", Now.AddMinutes(1));
        await store.UpsertAsync(second, cancellationToken);

        Assert.Equal(0, store.MessageCountForTests(first.Id));
        Assert.Empty(await store.GetHistoryAsync(first.Id, "tenant-1", 50, cancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_UpdatingExistingSession_DoesNotEvict()
    {
        var store = new InMemoryChatStore(new InMemoryChatStoreOptions { MaxSessions = 2 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var older = new ChatSession(Guid.NewGuid(), "tenant-1", Now);
        var newer = new ChatSession(Guid.NewGuid(), "tenant-1", Now.AddMinutes(1));
        await store.UpsertAsync(older, cancellationToken);
        await store.UpsertAsync(newer, cancellationToken);

        await store.UpsertAsync(newer with { Title = "renamed" }, cancellationToken);

        Assert.Equal(2, store.SessionCountForTests);
        Assert.NotNull(await store.GetAsync(older.Id, "tenant-1", cancellationToken));
    }

    [Fact]
    public async Task AddAsync_KeepsOnlyNewestMessagesOfEachSession()
    {
        var store = new InMemoryChatStore(new InMemoryChatStoreOptions { MaxMessagesPerSession = 3 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var session = new ChatSession(Guid.NewGuid(), "tenant-1", Now);
        await store.UpsertAsync(session, cancellationToken);
        var messages = Enumerable.Range(0, 5)
            .Select(index => Message(session.Id, Now.AddSeconds(index), $"message-{index}"))
            .ToArray();

        foreach (var message in messages)
        {
            await store.AddAsync(message, cancellationToken);
        }

        Assert.Equal(3, store.MessageCountForTests(session.Id));
        var history = await store.GetHistoryAsync(session.Id, "tenant-1", 50, cancellationToken);
        Assert.Equal(["message-2", "message-3", "message-4"], history.Select(message => message.Content));
    }

    [Fact]
    public async Task AddAsync_MessageCapIsPerSession()
    {
        var store = new InMemoryChatStore(new InMemoryChatStoreOptions { MaxMessagesPerSession = 2 });
        var cancellationToken = TestContext.Current.CancellationToken;
        var busy = Guid.NewGuid();
        var quiet = Guid.NewGuid();
        await store.AddAsync(Message(quiet, Now), cancellationToken);
        for (var index = 0; index < 4; index++)
        {
            await store.AddAsync(Message(busy, Now.AddSeconds(index)), cancellationToken);
        }

        Assert.Equal(2, store.MessageCountForTests(busy));
        Assert.Equal(1, store.MessageCountForTests(quiet));
    }

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(1, 0)]
    public void Constructor_RejectsNonPositiveCaps(int maxSessions, int maxMessagesPerSession)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemoryChatStore(new InMemoryChatStoreOptions
        {
            MaxSessions = maxSessions,
            MaxMessagesPerSession = maxMessagesPerSession
        }));
    }

    private static ChatMessageRecord Message(Guid sessionId, DateTimeOffset createdAt, string? content = null)
        => new(Guid.NewGuid(), sessionId, ChatRole.User, createdAt)
        {
            Content = content ?? "message",
            TenantId = "tenant-1"
        };
}
