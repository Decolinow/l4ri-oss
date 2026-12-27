using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// The query excerpts of search audit entries follow the user's erasure and the tenant retention
/// window; the rest of the entry is kept for traceability.
/// </summary>
public sealed class MemorySearchAuditRedactionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<MemoryAuditEntry> SearchEntryAsync(
        IMemoryAuditStore audit, string tenant, string user, TimeSpan age, string text = "my secret question")
    {
        var entry = new MemoryAuditEntry(Guid.NewGuid(), tenant, user, MemoryAuditAction.Search, text, DateTimeOffset.UtcNow - age)
        {
            SessionId = "session-1",
            ResolvedStrategy = "ScoreMerge",
            PerBackendScores = new Dictionary<string, double> { ["fulltext"] = 0.42 },
            FusedScore = 0.42
        };
        await audit.RecordAsync(entry, Ct);
        return entry;
    }

    private static async Task<MemoryAuditEntry> FindAsync(IMemoryAuditStore audit, MemoryAuditEntry entry)
        => (await audit.ListAsync(entry.TenantId, entry.UserId, 100, Ct)).Single(candidate => candidate.Id == entry.Id);

    private sealed class DeletableBackend : IMemoryBackend
    {
        public bool FailDeletes { get; set; }
        public string BackendName => "deletable";
        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => FailDeletes ? throw new InvalidOperationException("backend down") : Task.FromResult(true);
    }

    [Fact]
    public async Task DeleteAllForUser_RedactsEverySearchExcerptOfThatUserOnly()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new DeletableBackend()], auditStore: audit);
        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);
        var mine = await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromHours(1));
        var otherUser = await SearchEntryAsync(audit, "tenant-a", "user-2", TimeSpan.FromHours(1));
        var otherTenant = await SearchEntryAsync(audit, "tenant-b", "user-1", TimeSpan.FromHours(1));

        var count = await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        Assert.Equal(1, count);
        var redacted = await FindAsync(audit, mine);
        Assert.Equal(MemoryAuditEntry.RedactedSearchDetail, redacted.Detail);
        Assert.NotNull(redacted.DeletedAt);
        Assert.Equal("my secret question", (await FindAsync(audit, otherUser)).Detail);
        Assert.Equal("my secret question", (await FindAsync(audit, otherTenant)).Detail);
    }

    [Fact]
    public async Task DeleteAllForUser_RedactsSearchExcerptsEvenWhenTheUserHasNoMemories_AndKeepsTheRestOfTheEntry()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new DeletableBackend()], auditStore: audit);
        var entry = await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromHours(1));

        var count = await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        Assert.Equal(0, count);
        var redacted = await FindAsync(audit, entry);
        Assert.Equal(MemoryAuditEntry.RedactedSearchDetail, redacted.Detail);
        Assert.Equal(entry.Timestamp, redacted.Timestamp);
        Assert.Equal("session-1", redacted.SessionId);
        Assert.Equal("ScoreMerge", redacted.ResolvedStrategy);
        Assert.Equal(0.42, redacted.FusedScore);
        Assert.Equal(0.42, redacted.PerBackendScores!["fulltext"]);
    }

    [Fact]
    public async Task DeleteAllForUser_IsIdempotent()
    {
        var audit = new InMemoryMemoryAuditStore();
        await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromHours(1));
        var service = new CompositeMemoryService([new DeletableBackend()], auditStore: audit);
        await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        var second = await audit.RedactSearchDetailsAsync("tenant-a", "user-1", null, DateTimeOffset.UtcNow, Ct);

        Assert.Equal(0, second);
    }

    [Fact]
    public async Task DeleteAllForUser_WhenAMemoryDeletionFails_ThrowsBeforeRedactingAndARetryCompletesBoth()
    {
        var audit = new InMemoryMemoryAuditStore();
        var backend = new DeletableBackend();
        var service = new CompositeMemoryService([backend], auditStore: audit);
        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: Ct);
        var entry = await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromHours(1));
        backend.FailDeletes = true;

        await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAllForUserAsync("tenant-a", "user-1", Ct));
        Assert.Equal("my secret question", (await FindAsync(audit, entry)).Detail);

        backend.FailDeletes = false;
        var count = await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        Assert.Equal(1, count);
        Assert.Equal(MemoryAuditEntry.RedactedSearchDetail, (await FindAsync(audit, entry)).Detail);
    }

    [Fact]
    public async Task RealSearchEntries_AreRedactedOnErasure()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new DeletableBackend()], auditStore: audit);
        await service.SearchAsync("tenant-a", "user-1", "where is my passport", limit: 3, cancellationToken: Ct);
        Assert.Contains(
            await audit.ListAsync("tenant-a", "user-1", 10, Ct),
            entry => entry.Action == MemoryAuditAction.Search && entry.Detail == MemoryAuditEntry.DescribeSearchQuery("where is my passport"));

        await service.DeleteAllForUserAsync("tenant-a", "user-1", Ct);

        var searches = (await audit.ListAsync("tenant-a", "user-1", 10, Ct)).Where(entry => entry.Action == MemoryAuditAction.Search).ToArray();
        Assert.NotEmpty(searches);
        Assert.All(searches, entry => Assert.Equal(MemoryAuditEntry.RedactedSearchDetail, entry.Detail));
    }

    [Fact]
    public async Task Sweep_RedactsSearchExcerptsOlderThanTheTenantRetentionAndKeepsNewerOnes()
    {
        var policies = new InMemoryMemoryPolicyStore();
        await policies.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId: null, IsEnabled: true, TimeSpan.FromDays(30), DateTimeOffset.UtcNow, "admin"), Ct);
        var audit = new InMemoryMemoryAuditStore();
        var old = await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromDays(40));
        var fresh = await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromDays(5));
        var otherTenant = await SearchEntryAsync(audit, "tenant-b", "user-1", TimeSpan.FromDays(80));
        var sweep = new MemoryRetentionSweepService(
            policies, audit, new Mock<IMemoryService>().Object, NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(Ct);

        Assert.Equal(MemoryAuditEntry.RedactedSearchDetail, (await FindAsync(audit, old)).Detail);
        Assert.Equal("my secret question", (await FindAsync(audit, fresh)).Detail);
        Assert.Equal("my secret question", (await FindAsync(audit, otherTenant)).Detail);
    }

    [Fact]
    public async Task Sweep_ATenantWithoutRetention_KeepsEverySearchExcerpt_AndAnAgentPeriodDoesNotApplyToThem()
    {
        var policies = new InMemoryMemoryPolicyStore();
        await policies.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId.Create(), IsEnabled: true, TimeSpan.FromDays(1), DateTimeOffset.UtcNow, "admin"), Ct);
        await policies.UpsertAsync(
            new MemoryGovernancePolicy("tenant-c", AgentId: null, IsEnabled: true, RetentionPeriod: null, DateTimeOffset.UtcNow, "admin"), Ct);
        var audit = new InMemoryMemoryAuditStore();
        var agentOnly = await SearchEntryAsync(audit, "tenant-a", "user-1", TimeSpan.FromDays(80));
        var noRetention = await SearchEntryAsync(audit, "tenant-c", "user-1", TimeSpan.FromDays(80));
        var sweep = new MemoryRetentionSweepService(
            policies, audit, new Mock<IMemoryService>().Object, NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(Ct);

        Assert.Equal("my secret question", (await FindAsync(audit, agentOnly)).Detail);
        Assert.Equal("my secret question", (await FindAsync(audit, noRetention)).Detail);
    }

    private static SaveMemoryCommand Command()
        => new("Prefers concise answers.", Guid.NewGuid().ToString(), Guid.CreateVersion7().ToString(), "preference", 4, "Useful in future conversations");
}

public sealed class MemorySearchAuditHashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class EmptyBackend : IMemoryBackend
    {
        public string BackendName => "empty";
        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    [Fact]
    public async Task ASearchAuditEntryKeepsOnlyTheHashAndTheLengthOfTheQuery()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new EmptyBackend()], auditStore: audit);
        const string query = "my very private question about my health";

        await service.SearchAsync("tenant-a", "user-1", query, cancellationToken: Ct);

        var entry = Assert.Single(await audit.ListAsync("tenant-a", "user-1", 10, Ct), item => item.Action == MemoryAuditAction.Search);
        Assert.DoesNotContain("private", entry.Detail);
        Assert.Equal(MemoryAuditEntry.DescribeSearchQuery(query), entry.Detail);
        Assert.EndsWith($";length:{query.Length}", entry.Detail);
        Assert.Equal(entry.Detail, MemoryAuditEntry.DescribeSearchQuery(query));
        Assert.NotEqual(entry.Detail, MemoryAuditEntry.DescribeSearchQuery(query + "!"));
    }

    [Fact]
    public async Task TheOffModeWritesNoSearchEntry()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService(
            [new EmptyBackend()], auditStore: audit, searchAudit: new MemorySearchAuditOptions { Mode = MemorySearchAuditMode.Off });

        await service.SearchAsync("tenant-a", "user-1", "anything", cancellationToken: Ct);

        Assert.Empty(await audit.ListAsync("tenant-a", "user-1", 10, Ct));
    }

    [Fact]
    public void TheOptionsAreReadFromConfigurationWithSafeFallbacks()
    {
        static MemorySearchAuditOptions Read(params (string Key, string Value)[] values)
            => MemorySearchAuditOptions.FromConfiguration(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build());

        var configured = Read(("Memory:SearchAudit:Mode", "off"), ("Memory:SearchAudit:RetentionDays", "30"));
        Assert.Equal(MemorySearchAuditMode.Off, configured.Mode);
        Assert.Equal(TimeSpan.FromDays(30), configured.Retention);

        var fallback = Read(("Memory:SearchAudit:Mode", "nonsense"), ("Memory:SearchAudit:RetentionDays", "0"));
        Assert.Equal(MemorySearchAuditMode.Hash, fallback.Mode);
        Assert.Equal(TimeSpan.FromDays(1), fallback.Retention);
        Assert.Equal(TimeSpan.FromDays(90), Read().Retention);
    }

    [Fact]
    public async Task TheSweepReadsTheExpiredWritesPageByPage()
    {
        var policies = new InMemoryMemoryPolicyStore();
        await policies.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId: null, IsEnabled: true, TimeSpan.FromDays(1), DateTimeOffset.UtcNow, "admin"), Ct);
        var audit = new InMemoryMemoryAuditStore();
        for (var i = 0; i < 1100; i++)
        {
            await audit.RecordAsync(
                new MemoryAuditEntry(Guid.NewGuid(), "tenant-a", "user-1", MemoryAuditAction.Write, "x", DateTimeOffset.UtcNow.AddDays(-5).AddSeconds(i)) { MemoryId = $"m{i}" }, Ct);
        }

        var deleted = new List<string>();
        var memory = new Mock<IMemoryService>();
        memory.Setup(service => service.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((_, _, id, _) => deleted.Add(id))
            .ReturnsAsync(true);
        var sweep = new MemoryRetentionSweepService(policies, audit, memory.Object, NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(Ct);

        Assert.Equal(1100, deleted.Distinct().Count());
    }

    [Fact]
    public async Task TheExpiredWritesPageFollowsTheKeysetCursor()
    {
        var audit = new InMemoryMemoryAuditStore();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            await audit.RecordAsync(new MemoryAuditEntry(Guid.NewGuid(), "t", "u", MemoryAuditAction.Write, "x", now.AddDays(-9).AddSeconds(i / 2)) { MemoryId = $"m{i}" }, Ct);
        }

        var seen = new List<Guid>();
        DateTimeOffset? at = null;
        Guid? id = null;
        while (true)
        {
            var page = await audit.ListExpiredWritesPageAsync("t", now, 2, at, id, Ct);
            seen.AddRange(page.Select(entry => entry.Id));
            if (page.Count < 2) break;
            at = page[^1].Timestamp;
            id = page[^1].Id;
        }

        Assert.Equal(5, seen.Distinct().Count());
    }

    [Fact]
    public async Task ThePurgeDeletesOnlySearchEntriesOlderThanTheCutoff()
    {
        var audit = new InMemoryMemoryAuditStore();
        var now = DateTimeOffset.UtcNow;
        await audit.RecordAsync(new MemoryAuditEntry(Guid.NewGuid(), "t", "u", MemoryAuditAction.Search, "old", now.AddDays(-100)), Ct);
        await audit.RecordAsync(new MemoryAuditEntry(Guid.NewGuid(), "t", "u", MemoryAuditAction.Search, "new", now.AddDays(-10)), Ct);
        await audit.RecordAsync(new MemoryAuditEntry(Guid.NewGuid(), "t", "u", MemoryAuditAction.Write, "memory", now.AddDays(-100)) { MemoryId = "m" }, Ct);

        var purged = await audit.PurgeSearchEntriesAsync(now - MemoryRetentionSweepService.SearchAuditRetention, Ct);

        Assert.Equal(1, purged);
        var left = await audit.ListAsync("t", "u", 10, Ct);
        Assert.Equal(["memory", "new"], left.Select(item => item.Detail).Order().ToArray());
    }
}
