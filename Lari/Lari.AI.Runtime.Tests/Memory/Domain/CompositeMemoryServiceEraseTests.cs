using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// The erasure of everything a user has must find the user's memories by the live write entries (a keyset query), not in a window of the
/// newest audit entries of any action: searches and deletes crowd the window, and a second window after the first deletions holds the
/// delete entries.
/// </summary>
public sealed class CompositeMemoryServiceEraseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SaveMemoryCommand Command()
        => new("Prefers concise answers.", Guid.NewGuid().ToString(), Guid.CreateVersion7().ToString(), "preference", 4, "Useful later");

    private static MemoryAuditEntry SearchEntry(string userId, DateTimeOffset at)
        => new(Guid.CreateVersion7(), "tenant-a", userId, MemoryAuditAction.Search, "query", at);

    [Fact]
    public async Task DeleteAllForUser_ErasesTheMemories_EvenWhenTheNewestAuditEntriesAreOnlySearches()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([backend], auditStore: audit);
        for (var index = 0; index < 5; index++)
        {
            await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);
        }

        // Auto-inject writes one search entry per turn: 250 newer entries than any write.
        var later = DateTimeOffset.UtcNow.AddMinutes(1);
        for (var index = 0; index < 250; index++)
        {
            await audit.RecordAsync(SearchEntry("user-1", later.AddSeconds(index)), Ct);
        }

        var count = await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        Assert.Equal(5, count);
        Assert.Equal(5, backend.DeletedIds.Count);
        Assert.Empty((await audit.QueryLiveWritesAsync("tenant-a", new MemoryMapQuery("user-1"), Ct)).Items);
    }

    [Fact]
    public async Task DeleteAllForUser_ErasesMoreMemoriesThanOneWindow()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([backend], auditStore: audit);
        for (var index = 0; index < 450; index++)
        {
            await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);
        }

        await service.SaveAsync("tenant-a", "user-2", Command(), cancellationToken: Ct);

        var count = await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        Assert.Equal(450, count);
        Assert.Equal(450, backend.DeletedIds.Distinct().Count());
        Assert.Empty((await audit.QueryLiveWritesAsync("tenant-a", new MemoryMapQuery("user-1"), Ct)).Items);
        Assert.Single((await audit.QueryLiveWritesAsync("tenant-a", new MemoryMapQuery("user-2"), Ct)).Items);
    }
}
