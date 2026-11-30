using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class InMemoryFullTextMemoryBackendTests
{
    [Fact]
    public async Task SearchAsync_MatchesOnKeywordOverlapAndIsolatesByTenantAndUser()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Prefers concise C# answers."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-a", "user-2", "session-1", "Prefers concise C# answers."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-b", "user-1", "session-1", "Prefers concise C# answers."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Uses TypeScript for the frontend."), cancellationToken: TestContext.Current.CancellationToken);

        var results = await backend.SearchAsync("tenant-a", "user-1", "concise C# answers", null, 5, cancellationToken: TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("Prefers concise C# answers.", result.Content);
    }

    [Fact]
    public async Task SearchAsync_RestrictsToSessionWhenProvided()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Prefers concise answers."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-2", "Prefers concise answers."), cancellationToken: TestContext.Current.CancellationToken);

        var results = await backend.SearchAsync("tenant-a", "user-1", "concise answers", "session-2", 5, cancellationToken: TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("session-2", result.SessionId);
    }

    [Fact]
    public async Task SearchAsync_RanksHigherTermCoverageFirst()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Prefers concise answers."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Prefers concise C# answers with examples."), cancellationToken: TestContext.Current.CancellationToken);

        var results = await backend.SearchAsync("tenant-a", "user-1", "concise C# answers", null, 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("Prefers concise C# answers with examples.", results[0].Content);
    }

    [Fact]
    public async Task SearchAsync_DoesNotMatchPartialWords()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "category list"), cancellationToken: TestContext.Current.CancellationToken);

        var results = await backend.SearchAsync("tenant-a", "user-1", "cat", null, 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task SearchAsync_IgnoresPunctuationInTheQuery()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "metric units"), cancellationToken: TestContext.Current.CancellationToken);

        var results = await backend.SearchAsync("tenant-a", "user-1", "units?", null, 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheMemoryAndReturnsFalseWhenAlreadyGone()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        var memory = Memory("tenant-a", "user-1", "session-1", "Prefers concise answers.");
        await backend.SaveAsync(memory, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(await backend.DeleteAsync("tenant-a", "user-1", memory.Id, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await backend.DeleteAsync("tenant-a", "user-1", memory.Id, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_ForAnotherUsersMemoryId_DoesNotDeleteIt()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        var owned = Memory("tenant-a", "user-1", "session-1", "Prefers concise answers.");
        await backend.SaveAsync(owned, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(await backend.DeleteAsync("tenant-a", "user-2", owned.Id, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await backend.DeleteAsync("tenant-b", "user-1", owned.Id, cancellationToken: TestContext.Current.CancellationToken));

        var remaining = await backend.SearchAsync("tenant-a", "user-1", "concise answers", null, 5, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(remaining);
    }

    private static UserMemory Memory(string tenantId, string userId, string sessionId, string content)
        => new(
            Guid.CreateVersion7().ToString(),
            content,
            tenantId,
            userId,
            sessionId,
            Guid.CreateVersion7().ToString(),
            "preference",
            4,
            "Useful in future conversations",
            DateTimeOffset.UtcNow);
}
