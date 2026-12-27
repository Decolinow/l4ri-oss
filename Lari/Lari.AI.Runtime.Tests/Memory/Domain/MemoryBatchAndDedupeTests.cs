using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Fusion;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryBatchAndDedupeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SaveMemoryCommand Command(string content = "Prefers concise answers.")
        => new(content, "session-1", "run-1", "preference", 4, "Useful later");

    [Fact]
    public async Task ConcurrentSavesOfTheSameContent_StoreOneMemory()
    {
        var backend = new SlowSearchBackend(new InMemoryFullTextMemoryBackend());
        var service = new CompositeMemoryService([backend], auditStore: new InMemoryMemoryAuditStore());

        var saved = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.SaveAsync("t", "u", Command(), cancellationToken: Ct), Ct)));

        Assert.Single(saved.Select(memory => memory.Id).Distinct());
        Assert.Single(await service.ListByUserAsync("t", "u", cancellationToken: Ct));
    }

    [Fact]
    public async Task ASaveRefusedBecauseAnotherReplicaStoredTheContent_ReturnsThatMemory()
    {
        var backend = new OtherReplicaBackend();
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([backend], auditStore: audit);

        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);

        Assert.Equal("theirs", saved.Id);
        Assert.Equal("theirs", Assert.Single(await service.ListByUserAsync("t", "u", cancellationToken: Ct)).MemoryId);
    }

    // The other replica's write lands between the duplicate check and this one, and the unique index refuses this one.
    private sealed class OtherReplicaBackend : IMemoryBackend
    {
        private UserMemory? _theirs;

        public string BackendName => "fulltext";
        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
        {
            _theirs = memory with { Id = "theirs" };
            throw new DuplicateMemoryException();
        }

        public Task<UserMemory?> FindByContentAsync(string tenantId, string userId, string content, CancellationToken cancellationToken = default)
            => Task.FromResult(_theirs);

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    [Fact]
    public async Task ADuplicateThatTheSearchDoesNotRankAmongTheFirstResults_IsStillFound()
    {
        var service = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore());
        var first = await service.SaveAsync("t", "u", Command("likes tea"), cancellationToken: Ct);
        for (var index = 0; index < 8; index++)
        {
            await service.SaveAsync("t", "u", Command($"likes tea number {index}"), cancellationToken: Ct);
        }

        var again = await service.SaveAsync("t", "u", Command("  Likes   TEA "), cancellationToken: Ct);

        Assert.Equal(first.Id, again.Id);
    }

    [Fact]
    public async Task TheRecallCheckOfManyMemories_AsksTheAuditStoreOnce()
    {
        var store = new Mock<IMemoryAuditStore>();
        store.Setup(s => s.GetDeletedMemoryIdsAsync("t", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["b"]);
        var injector = new MemoryContextInjector(Mock.Of<IMemoryService>(), auditStore: store.Object);

        var deleted = await injector.GetDeletedMemoryIdsAsync("t", ["a", "b", "c"], Ct);

        Assert.Equal(["b"], deleted);
        store.Verify(s => s.GetDeletedMemoryIdsAsync("t", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(s => s.GetWriteEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void TheFusedRanker_KeepsTheReferencedChunks()
    {
        var chunk = new ReferencedChunk("chunk-1", "text", "doc-1", 0);
        var result = new MemorySearchResult("m-1", "content", 0.9, "s", "c", 3, "r", DateTimeOffset.UtcNow, [chunk]);
        var ranker = new FusedMemoryRanker(new WeightedLinearFusion(new Dictionary<string, double> { ["graph"] = 1 }), MemoryRankingStrategyKind.WeightedFusion);

        var ranked = ranker.Rank(
            new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["graph"] = [result] },
            new MemoryRankingPolicy("t", null, MemoryRankingStrategyKind.WeightedFusion, 20, 5, null, 0, 0, false, null, false, null,
                DateTimeOffset.UtcNow, "system", null));

        Assert.Equal([chunk], Assert.Single(ranked).ReferencedChunks);
    }

    private sealed class SlowSearchBackend(IMemoryBackend inner) : IMemoryBackend
    {
        public string BackendName => inner.BackendName;
        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
            => inner.SaveAsync(memory, cancellationToken);

        public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
        {
            var found = await inner.SearchAsync(tenantId, userId, query, sessionId, limit, cancellationToken);
            await Task.Delay(50, cancellationToken);
            return found;
        }

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(tenantId, userId, memoryId, cancellationToken);
    }
}
