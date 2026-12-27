using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// A memory that is stored must be listed and erased: a failed audit write is undone or repaired, the list reads the live writes (not
/// a window of every action), the erase-everything path removes what no audit entry names, and a delete never touches another user's memory.
/// </summary>
public sealed class CompositeMemoryServiceErasureAndAuditTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SaveMemoryCommand Command(string content = "Prefers concise answers.")
        => new(content, Guid.NewGuid().ToString(), Guid.CreateVersion7().ToString(), "preference", 4, "Useful later");

    [Fact]
    public async Task Save_WhenTheAuditWriteFails_UndoesTheSave_AndARetryIsListed()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        var audit = new FailingAuditStore(new InMemoryMemoryAuditStore()) { FailedRecords = 1 };
        var service = new CompositeMemoryService([backend], auditStore: audit);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct));
        Assert.Empty(await backend.SearchAsync("tenant-a", "user-1", "concise", null, 10, Ct));

        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);

        var listed = await service.ListByUserAsync("tenant-a", "user-1", cancellationToken: Ct);
        Assert.Single(listed);
        Assert.Single(await backend.SearchAsync("tenant-a", "user-1", "concise", null, 10, Ct));
    }

    [Fact]
    public async Task Save_WhenTheAuditWriteAndTheCompensationFail_TheNextSaveAuditsTheStoredMemory()
    {
        var backend = new UndeletableBackend();
        var audit = new FailingAuditStore(new InMemoryMemoryAuditStore()) { FailedRecords = 1 };
        var service = new CompositeMemoryService([backend], auditStore: audit);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct));
        Assert.Empty(await service.ListByUserAsync("tenant-a", "user-1", cancellationToken: Ct));

        // The model retries: the duplicate lookup finds the stored text and the missing audit entry is written.
        var saved = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);

        var listed = await service.ListByUserAsync("tenant-a", "user-1", cancellationToken: Ct);
        Assert.Equal(saved.Id, Assert.Single(listed).MemoryId);
        Assert.Equal(1, backend.Count);
    }

    [Fact]
    public async Task List_ReturnsTheLiveWrites_EvenWhenTheNewestEntriesAreSearches()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()], auditStore: audit);
        for (var index = 0; index < 3; index++)
        {
            await service.SaveAsync("tenant-a", "user-1", Command($"Fact number {index} about the user."), cancellationToken: Ct);
        }

        var later = DateTimeOffset.UtcNow.AddMinutes(1);
        for (var index = 0; index < 1_500; index++)
        {
            await audit.RecordAsync(
                new MemoryAuditEntry(Guid.CreateVersion7(), "tenant-a", "user-1", MemoryAuditAction.Search, "query", later.AddSeconds(index)), Ct);
        }

        var listed = await service.ListByUserAsync("tenant-a", "user-1", 200, Ct);

        Assert.Equal(3, listed.Count);
    }

    [Fact]
    public async Task List_PagesPastOneQueryPage_AndHonoursTheLimit()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore());
        for (var index = 0; index < 650; index++)
        {
            await service.SaveAsync("tenant-a", "user-1", Command($"Distinct fact {index}."), cancellationToken: Ct);
        }

        Assert.Equal(650, (await service.ListByUserAsync("tenant-a", "user-1", 1_000, Ct)).Count);
        Assert.Equal(400, (await service.ListByUserAsync("tenant-a", "user-1", 400, Ct)).Count);
    }

    [Fact]
    public async Task DeleteAllForUser_RemovesAMemoryNoAuditEntryNames_FromEveryBackend()
    {
        var first = new InMemoryFullTextMemoryBackend();
        var second = new InMemoryFullTextMemoryBackend();
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([first, second], auditStore: audit);
        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);
        var orphan = new UserMemory(
            "orphan-1", "Orphan memory without audit.", "tenant-a", "user-1", "s", "r", "fact", 3, "x", DateTimeOffset.UtcNow);
        await first.SaveAsync(orphan, Ct);
        await second.SaveAsync(orphan, Ct);
        var other = new UserMemory(
            "other-1", "Orphan memory without audit.", "tenant-a", "user-2", "s", "r", "fact", 3, "x", DateTimeOffset.UtcNow);
        await first.SaveAsync(other, Ct);

        await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        Assert.Null(await first.GetAsync("tenant-a", "user-1", "orphan-1", Ct));
        Assert.Null(await second.GetAsync("tenant-a", "user-1", "orphan-1", Ct));
        Assert.Empty(await first.SearchAsync("tenant-a", "user-1", "memory orphan concise", null, 10, Ct));
        Assert.NotNull(await first.GetAsync("tenant-a", "user-2", "other-1", Ct));
    }

    [Fact]
    public async Task DeleteAllForUser_WhenABackendCannotEraseByOwner_ReportsTheTier()
    {
        var service = new CompositeMemoryService([new ThrowingEraseBackend()], auditStore: new InMemoryMemoryAuditStore());

        var ex = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAllForUserAsync("tenant-a", "user-1", Ct));

        Assert.Contains("throwing-erase", ex.FailedTiers);
    }

    [Fact]
    public async Task Delete_OfAnotherUsersMemoryId_ReturnsFalse_AndKeepsTheMemoryListed()
    {
        var backend = new InMemoryFullTextMemoryBackend();
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([backend], auditStore: audit);
        var saved = await service.SaveAsync("t", "userA", Command(), cancellationToken: Ct);

        var deleted = await service.DeleteAsync("t", "userB", saved.Id, Ct);

        Assert.False(deleted);
        Assert.Equal(saved.Id, Assert.Single(await service.ListByUserAsync("t", "userA", cancellationToken: Ct)).MemoryId);
        Assert.NotNull(await backend.GetAsync("t", "userA", saved.Id, Ct));
        Assert.DoesNotContain(
            await audit.ListAsync("t", null, 50, Ct), entry => entry.Action == MemoryAuditAction.Delete);
    }

    private sealed class FailingAuditStore(IMemoryAuditStore inner) : IMemoryAuditStore
    {
        public int FailedRecords { get; set; }

        public ValueTask RecordAsync(MemoryAuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (FailedRecords > 0)
            {
                FailedRecords--;
                throw new TimeoutException("The audit store timed out.");
            }

            return inner.RecordAsync(entry, cancellationToken);
        }

        public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListAsync(string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, limit, cancellationToken);

        public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(string tenantId, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
            => inner.ListExpiredWritesAsync(tenantId, olderThan, cancellationToken);

        public ValueTask<MemoryAuditEntry?> GetWriteEntryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
            => inner.GetWriteEntryAsync(tenantId, memoryId, cancellationToken);

        public ValueTask<MemoryMapPage> QueryLiveWritesAsync(string tenantId, MemoryMapQuery query, CancellationToken cancellationToken = default)
            => inner.QueryLiveWritesAsync(tenantId, query, cancellationToken);

        public ValueTask<MemoryMapGroupResult> CountLiveWritesAsync(string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, CancellationToken cancellationToken = default)
            => inner.CountLiveWritesAsync(tenantId, query, by, cancellationToken);

        public ValueTask<int> RedactSearchDetailsAsync(string tenantId, string? userId, DateTimeOffset? olderThan, DateTimeOffset redactedAt, CancellationToken cancellationToken = default)
            => inner.RedactSearchDetailsAsync(tenantId, userId, olderThan, redactedAt, cancellationToken);

        public ValueTask MarkDeletedAsync(string tenantId, string memoryId, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
            => inner.MarkDeletedAsync(tenantId, memoryId, deletedAt, cancellationToken);
    }

    /// <summary>A full-text backend whose delete by id always fails, so the compensation of a failed audit write cannot undo the save.</summary>
    private sealed class UndeletableBackend : IMemoryBackend
    {
        private readonly InMemoryFullTextMemoryBackend _inner = new();

        public int Count { get; private set; }
        public string BackendName => "fulltext";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;

        public async Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
        {
            await _inner.SaveAsync(memory, cancellationToken);
            Count++;
        }

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => _inner.SearchAsync(tenantId, userId, query, sessionId, limit, cancellationToken);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => throw new TimeoutException("The backend is down.");
    }

    private sealed class ThrowingEraseBackend : IMemoryBackend
    {
        public string BackendName => "throwing-erase";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<int> DeleteAllForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Cannot erase by owner.");
    }
}
