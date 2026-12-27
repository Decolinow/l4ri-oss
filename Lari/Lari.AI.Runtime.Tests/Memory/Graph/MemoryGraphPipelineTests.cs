#pragma warning disable xUnit1051 // in-process fakes: there is nothing to cancel
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan span) => _now += span;
}

internal sealed class FakeMemoryService : IMemoryService
{
    public Dictionary<(string Tenant, string User, string Id), UserMemory> Memories { get; } = [];

    public Action<string>? OnGet { get; set; }

    public UserMemory Add(string tenant, string user, string id, string content, params string[] tags)
    {
        var memory = new UserMemory(id, content, tenant, user, "s1", "r1", "fact", 3, "reason", DateTimeOffset.Parse("2026-01-01T00:00:00Z"), null, tags);
        Memories[(tenant, user, id)] = memory;
        return memory;
    }

    public Task<UserMemory?> GetAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
    {
        OnGet?.Invoke(memoryId);
        return Task.FromResult(Memories.GetValueOrDefault((tenantId, userId, memoryId)));
    }

    public Task<UserMemory> SaveAsync(string tenantId, string userId, SaveMemoryCommand command, AgentId? agentId = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId = null, int limit = 5, AgentId? agentId = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        => Task.FromResult(Memories.Remove((tenantId, userId, memoryId)));

    public Task<IReadOnlyList<MemoryAuditEntry>> ListByUserAsync(string tenantId, string userId, int limit = 200, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<int> DeleteAllForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}

internal sealed class ScriptedExtractor(string version = "mg-ext/test") : IMemoryGraphExtractor
{
    public string Version { get; } = version;

    public int Calls { get; private set; }

    public Func<MemoryGraphExtractionRequest, MemoryGraphExtraction> Script { get; set; } = _ => Extraction.Empty;

    public Task<MemoryGraphExtraction> ExtractAsync(MemoryGraphExtractionRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Script(request));
    }
}

internal static class Extraction
{
    public static readonly MemoryGraphExtraction Empty = new([], [], new ExtractionStats());

    public static ExtractedEntity Entity(string name, string type, string content, double confidence = 0.9)
    {
        var start = content.IndexOf(name, StringComparison.Ordinal);
        var key = EntityResolver.CanonicalKey(type, name);
        return new ExtractedEntity(
            EntityResolver.EntityId("t1", "u1", key), name, type, key, [], new Evidence(name, start, start + name.Length, GroundingKind.Exact), confidence);
    }

    public static ExtractedRelation Relation(
        string memoryId, string source, string type, ExtractedEntity target, string content, string quote,
        RelationPolarity polarity = RelationPolarity.Affirmed, double confidence = 0.8, bool verified = false)
    {
        var start = content.IndexOf(quote, StringComparison.Ordinal);
        return new ExtractedRelation(
            EntityResolver.RelationId(memoryId, source, type, target.Id, polarity), source, type, target.Id,
            new Evidence(quote, start, start + quote.Length, GroundingKind.Exact), confidence, verified, polarity);
    }
}

public sealed class MemoryGraphJobStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-01T10:00:00Z");

    internal static MemoryGraphJob Job(string id, string tenant = "t1", string memory = "m1", string user = "u1",
        MemoryGraphJobState state = MemoryGraphJobState.Pending, DateTimeOffset? next = null, DateTimeOffset? updated = null)
        => new(id, tenant, user, memory, "hash", "v1", state, 0, next ?? Now, Now, updated ?? Now);

    [Fact]
    public async Task Enqueue_IsIdempotentForALiveJobAndResetsAFailedOne()
    {
        var store = new InMemoryMemoryGraphJobStore();
        await store.EnqueueAsync(Job("a"));
        await store.EnqueueAsync(Job("a") with { Attempts = 9 });
        Assert.Equal(0, (await store.GetAsync("t1", "a"))!.Attempts);

        await store.UpdateAsync(Job("a", state: MemoryGraphJobState.Dead) with { Attempts = 5 });
        await store.EnqueueAsync(Job("a"));

        var job = (await store.GetAsync("t1", "a"))!;
        Assert.Equal(MemoryGraphJobState.Pending, job.State);
        Assert.Equal(0, job.Attempts);
    }

    [Fact]
    public async Task Claim_TakesDueJobsWithALease_AndRoundRobinsAcrossTenants()
    {
        var store = new InMemoryMemoryGraphJobStore();
        for (var i = 0; i < 3; i++)
        {
            await store.EnqueueAsync(Job($"a{i}", "tenantA", $"ma{i}", next: Now.AddSeconds(-10 + i)));
        }

        await store.EnqueueAsync(Job("b0", "tenantB", "mb0", next: Now));
        await store.EnqueueAsync(Job("later", "tenantB", "mb1", next: Now.AddHours(1)));

        var claimed = await store.ClaimDueAsync(Now, Now.AddMinutes(5), 2);

        Assert.Equal(["tenantA", "tenantB"], claimed.Select(job => job.TenantId).Order().ToArray());
        Assert.All(claimed, job => Assert.Equal(MemoryGraphJobState.Running, job.State));
        Assert.All(claimed, job => Assert.Equal(Now.AddMinutes(5), job.LeaseUntil));
        Assert.Equal(2, (await store.ClaimDueAsync(Now, Now.AddMinutes(5), 10)).Count);
        Assert.Empty(await store.ClaimDueAsync(Now, Now.AddMinutes(5), 10));
    }

    [Fact]
    public async Task Claim_TakesAnExpiredLeaseAgain_AndNeverAFailedJobBeforeItsTime()
    {
        var store = new InMemoryMemoryGraphJobStore();
        await store.EnqueueAsync(Job("a"));
        await store.ClaimDueAsync(Now, Now.AddMinutes(5), 1);
        await store.UpdateAsync(Job("f", memory: "m2", state: MemoryGraphJobState.Failed, next: Now.AddMinutes(30)));
        await store.EnqueueAsync(Job("f", memory: "m2", state: MemoryGraphJobState.Failed, next: Now.AddMinutes(30)));

        Assert.Empty(await store.ClaimDueAsync(Now.AddMinutes(1), Now.AddMinutes(6), 5));
        var later = await store.ClaimDueAsync(Now.AddMinutes(6), Now.AddMinutes(11), 5);
        Assert.Equal("a", Assert.Single(later).Id);
    }

    [Fact]
    public async Task Requeue_ResetsFailedDeadAndSkippedJobs_Only()
    {
        var store = new InMemoryMemoryGraphJobStore();
        await store.EnqueueAsync(Job("done", memory: "m1", state: MemoryGraphJobState.Done));
        foreach (var (id, state) in new[] { ("dead", MemoryGraphJobState.Dead), ("budget", MemoryGraphJobState.SkippedBudget), ("failed", MemoryGraphJobState.Failed) })
        {
            await store.EnqueueAsync(Job(id, memory: id, state: state));
            await store.UpdateAsync(Job(id, memory: id, state: state) with { Attempts = 5, ErrorCode = "x" });
        }

        await store.EnqueueAsync(Job("other", "t2", "mo", state: MemoryGraphJobState.Dead));
        var count = await store.RequeueAsync("t1", null, null, 100, Now);

        Assert.Equal(3, count);
        Assert.Equal(MemoryGraphJobState.Done, (await store.GetAsync("t1", "done"))!.State);
        var requeued = (await store.GetAsync("t1", "dead"))!;
        Assert.Equal((MemoryGraphJobState.Pending, 0, null), (requeued.State, requeued.Attempts, requeued.ErrorCode));
        Assert.Equal(MemoryGraphJobState.Dead, (await store.GetAsync("t2", "other"))!.State);
        Assert.Equal(1, await store.RequeueAsync("t2", "u1", ["other"], 10, Now));
    }

    [Fact]
    public async Task DeleteAndPurge_RemoveWhatTheyShould_AndCountsAreByState()
    {
        var store = new InMemoryMemoryGraphJobStore();
        await store.EnqueueAsync(Job("a", memory: "m1"));
        await store.EnqueueAsync(Job("b", memory: "m2", user: "u2"));
        await store.EnqueueAsync(Job("old", memory: "m3", state: MemoryGraphJobState.Dead, updated: Now.AddDays(-8)));
        await store.EnqueueAsync(Job("new", memory: "m4", state: MemoryGraphJobState.Dead, updated: Now.AddDays(-1)));
        await store.EnqueueAsync(Job("oldDone", memory: "m5", state: MemoryGraphJobState.Done, updated: Now.AddDays(-30)));

        var counts = await store.CountAsync("t1", null);
        Assert.Equal(2, counts.Get(MemoryGraphJobState.Dead));
        Assert.Equal(0, counts.Get(MemoryGraphJobState.Failed));

        Assert.Equal(1, await store.PurgeAsync([MemoryGraphJobState.Failed, MemoryGraphJobState.Dead], Now.AddDays(-7)));
        Assert.Null(await store.GetAsync("t1", "old"));
        Assert.NotNull(await store.GetAsync("t1", "oldDone"));
        Assert.Equal(1, await store.DeleteForMemoryAsync("t1", "m1"));
        Assert.Equal(1, await store.DeleteForUserAsync("t1", "u2"));
        Assert.Equal("m4", (await store.GetByMemoryAsync("t1", "m4"))!.MemoryId);
        Assert.Equal(2, (await store.ListAsync("t1", null, null, 10, 0)).Count);
        Assert.Single(await store.ListAsync("t1", null, [MemoryGraphJobState.Dead], 10, 0));
    }

    [Fact]
    public async Task QueueStats_ReportThePendingCountAndTheOldest()
    {
        var store = new InMemoryMemoryGraphJobStore();
        await store.EnqueueAsync(Job("a") with { CreatedAt = Now.AddMinutes(-9) });
        await store.EnqueueAsync(Job("b", memory: "m2"));

        var (pending, oldest) = await store.GetQueueStatsAsync();

        Assert.Equal(2, pending);
        Assert.Equal(Now.AddMinutes(-9), oldest);
    }
}

public sealed class MemoryGraphExtractionServiceTests
{
    private const string Content = "Trabalho na Acme Logística e moro em Belo Horizonte.";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-06-01T10:00:00Z");

    private sealed class Harness
    {
        public InMemoryMemoryGraphJobStore Jobs { get; } = new();
        public InMemoryMemoryGraphStore Graph { get; } = new();
        public FakeMemoryService Memories { get; } = new();
        public ScriptedExtractor Extractor { get; } = new();
        public TestClock Clock { get; } = new(Start);
        public MemoryGraphOptions Options { get; } = new() { Worker = new() { MaxAttempts = 3, RetryDelayMinutes = [1, 5, 30] } };
        public IMemoryGraphStoreResolver Stores { get; set; }
        public MemoryGraphExtractionService Service { get; private set; } = null!;

        public Harness()
        {
            Stores = Graph;
            Memories.Add("t1", "u1", "m1", Content, "work");
            Rebuild();
        }

        public Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemoryTenantStore Tenants { get; } = new();

        public void Rebuild() => Service = new MemoryGraphExtractionService(Jobs, Extractor, Memories, Stores, Options, null, Clock, Tenants);

        public async Task<MemoryGraphJob> EnqueueAsync(string memoryId = "m1")
        {
            var hook = new MemoryGraphSaveHook(Jobs, Extractor, Clock);
            await hook.OnMemorySavedAsync(Memories.Memories[("t1", "u1", memoryId)], "agent-1", "Helper", default);
            return (await Jobs.GetByMemoryAsync("t1", memoryId))!;
        }
    }

    private static MemoryGraphExtraction Acme()
    {
        var acme = Extraction.Entity("Acme Logística", "organization", Content);
        return new MemoryGraphExtraction(
            [acme],
            [Extraction.Relation("m1", MemoryGraphVocabulary.UserSubject, "works_at", acme, Content, "Trabalho na Acme Logística")],
            new ExtractionStats(Calls: 1));
    }

    [Fact]
    public async Task AJobOfASuspendedTenantCallsNoModelAndWaitsWithoutSpendingAttempts()
    {
        var h = new Harness();
        var tenant = await h.Tenants.CreateAsync(
            new Lari.AI.Core.Identity.Domain.Tenant("t1", "t1", Lari.AI.Core.Identity.Domain.TenantStatus.Active, false, Start, Start));
        await h.Tenants.UpdateAsync(tenant with { Status = Lari.AI.Core.Identity.Domain.TenantStatus.Suspended });
        await h.EnqueueAsync();

        await h.Service.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, h.Extractor.Calls);
        var held = (await h.Jobs.GetByMemoryAsync("t1", "m1"))!;
        Assert.Equal((MemoryGraphJobState.Pending, 0), (held.State, held.Attempts));
        Assert.True(held.NextAttemptAt > Start);
    }

    [Fact]
    public async Task SaveHook_QueuesOnePendingJobWithTheAttributionAndIsIdempotent()
    {
        var h = new Harness();

        var job = await h.EnqueueAsync();
        await h.EnqueueAsync();

        Assert.Equal(MemoryGraphJobState.Pending, job.State);
        Assert.Equal(("agent-1", "Helper", "s1"), (job.AgentId, job.AgentName, job.SessionId));
        Assert.Equal(MemoryGraphJobKeys.ContentHash(Content), job.ContentHash);
        Assert.Equal("mg-ext/test", job.ExtractorVersion);
        Assert.Equal(1, (await h.Jobs.CountAsync("t1", null)).Get(MemoryGraphJobState.Pending));
        Assert.Equal(0, h.Extractor.Calls);
    }

    [Fact]
    public async Task Success_WritesTheGraphAndMarksTheJobDone()
    {
        var h = new Harness();
        h.Extractor.Script = _ => Acme();
        var job = await h.EnqueueAsync();

        Assert.Equal(1, await h.Service.RunOnceAsync(default));

        var done = (await h.Jobs.GetAsync("t1", job.Id))!;
        Assert.Equal(MemoryGraphJobState.Done, done.State);
        Assert.Equal(1, done.Counts!.Calls);
        var detail = (await h.Graph.GetMemoryAsync("t1", "u1", "m1", default))!;
        Assert.Equal("done", detail.ExtractionState);
        Assert.Equal("mg-ext/test", detail.ExtractorVersion);
        Assert.Single(detail.Relations);
        Assert.Equal(0, await h.Service.RunOnceAsync(default));
    }

    [Fact]
    public async Task NothingToExtract_IsAnEmptyJobAndAnEmptyMemoryNode()
    {
        var h = new Harness();
        var job = await h.EnqueueAsync();

        await h.Service.RunOnceAsync(default);

        Assert.Equal(MemoryGraphJobState.Empty, (await h.Jobs.GetAsync("t1", job.Id))!.State);
        Assert.Equal("empty", (await h.Graph.GetMemoryAsync("t1", "u1", "m1", default))!.ExtractionState);
    }

    [Fact]
    public async Task Budget_SkipsTheJobWithoutRetrying()
    {
        var h = new Harness();
        h.Extractor.Script = _ => throw new MemoryGraphExtractionException(MemoryGraphErrorCodes.Budget, "used up");
        var job = await h.EnqueueAsync();

        await h.Service.RunOnceAsync(default);
        h.Clock.Advance(TimeSpan.FromDays(1));

        var skipped = (await h.Jobs.GetAsync("t1", job.Id))!;
        Assert.Equal(MemoryGraphJobState.SkippedBudget, skipped.State);
        Assert.Equal("budget", skipped.ErrorCode);
        Assert.Equal(0, await h.Service.RunOnceAsync(default));
        Assert.Equal(1, h.Extractor.Calls);
    }

    [Fact]
    public async Task TransientFailure_BacksOffThenDiesAfterTheAttempts()
    {
        var h = new Harness();
        h.Extractor.Script = _ => throw new MemoryGraphExtractionException(MemoryGraphErrorCodes.ProviderError, "boom");
        var job = await h.EnqueueAsync();

        await h.Service.RunOnceAsync(default);
        var first = (await h.Jobs.GetAsync("t1", job.Id))!;
        Assert.Equal((MemoryGraphJobState.Failed, 1, "provider_error"), (first.State, first.Attempts, first.ErrorCode));
        Assert.Equal(Start.AddMinutes(1), first.NextAttemptAt);
        Assert.Equal(0, await h.Service.RunOnceAsync(default));

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.Service.RunOnceAsync(default);
        Assert.Equal(Start.AddMinutes(1 + 5), (await h.Jobs.GetAsync("t1", job.Id))!.NextAttemptAt);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.Service.RunOnceAsync(default);
        var dead = (await h.Jobs.GetAsync("t1", job.Id))!;
        Assert.Equal((MemoryGraphJobState.Dead, 3), (dead.State, dead.Attempts));
        h.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await h.Service.RunOnceAsync(default));
        Assert.Equal(3, h.Extractor.Calls);
    }

    [Fact]
    public async Task FinalError_IsDeadImmediately()
    {
        var h = new Harness();
        h.Extractor.Script = _ => throw new MemoryGraphExtractionException(MemoryGraphErrorCodes.InvalidInput, "bad");
        var job = await h.EnqueueAsync();

        await h.Service.RunOnceAsync(default);

        Assert.Equal(MemoryGraphJobState.Dead, (await h.Jobs.GetAsync("t1", job.Id))!.State);
    }

    [Fact]
    public async Task MemoryDeletedBeforeTheCall_DropsTheJobWithoutAModelCall()
    {
        var h = new Harness();
        var job = await h.EnqueueAsync();
        await h.Memories.DeleteAsync("t1", "u1", "m1");

        await h.Service.RunOnceAsync(default);

        Assert.Null(await h.Jobs.GetAsync("t1", job.Id));
        Assert.Equal(0, h.Extractor.Calls);
    }

    [Fact]
    public async Task MemoryDeletedWhileTheModelWorks_LeavesNothingBehind()
    {
        var h = new Harness();
        h.Extractor.Script = _ =>
        {
            h.Memories.Memories.Remove(("t1", "u1", "m1"));
            return Acme();
        };
        var job = await h.EnqueueAsync();

        await h.Service.RunOnceAsync(default);

        Assert.Null(await h.Jobs.GetAsync("t1", job.Id));
        Assert.Null(await h.Graph.GetMemoryAsync("t1", "u1", "m1", default));
    }

    [Fact]
    public async Task NoGraphStore_SkipsAsDisabled_AndAStoreFailureIsTransient()
    {
        var h = new Harness { Stores = new NoStoreResolver() };
        h.Rebuild();
        var job = await h.EnqueueAsync();
        await h.Service.RunOnceAsync(default);
        Assert.Equal(MemoryGraphJobState.SkippedDisabled, (await h.Jobs.GetAsync("t1", job.Id))!.State);
        Assert.Equal(0, h.Extractor.Calls);

        var failing = new Harness { Stores = new ThrowingResolver() };
        failing.Rebuild();
        var second = await failing.EnqueueAsync();
        await failing.Service.RunOnceAsync(default);
        var failed = (await failing.Jobs.GetAsync("t1", second.Id))!;
        Assert.Equal((MemoryGraphJobState.Failed, "store_unavailable"), (failed.State, failed.ErrorCode));
    }

    [Fact]
    public async Task Erasure_RemovesTheJobsAndTheGraphOfAMemoryAndOfAUser()
    {
        var h = new Harness();
        h.Extractor.Script = _ => Acme();
        h.Memories.Add("t1", "u1", "m2", Content);
        await h.EnqueueAsync();
        await h.EnqueueAsync("m2");
        await h.Service.RunOnceAsync(default);
        await h.Service.RunOnceAsync(default);
        var erasure = new MemoryGraphErasure(h.Jobs, h.Graph);

        await erasure.DeleteMemoryAsync("t1", "u1", "m1", default);
        Assert.Null(await h.Graph.GetMemoryAsync("t1", "u1", "m1", default));
        Assert.Null(await h.Jobs.GetByMemoryAsync("t1", "m1"));
        Assert.NotNull(await h.Graph.GetMemoryAsync("t1", "u1", "m2", default));

        await erasure.DeleteUserAsync("t1", "u1", default);
        Assert.Null(await h.Graph.GetMemoryAsync("t1", "u1", "m2", default));
        Assert.Null(await h.Jobs.GetByMemoryAsync("t1", "m2"));
    }

    [Fact]
    public async Task Reconciliation_RemovesGraphOfMissingMemories_AndPurgesOldFailedJobs()
    {
        var h = new Harness();
        h.Extractor.Script = _ => Acme();
        h.Memories.Add("t1", "u1", "m2", Content);
        await h.EnqueueAsync();
        await h.EnqueueAsync("m2");
        await h.Service.RunOnceAsync(default);
        await h.Service.RunOnceAsync(default);
        h.Memories.Memories.Remove(("t1", "u1", "m2"));
        await h.Jobs.EnqueueAsync(MemoryGraphJobStoreTests.Job("old", memory: "mo", state: MemoryGraphJobState.Failed, updated: Start.AddDays(-8)));
        await h.Jobs.EnqueueAsync(MemoryGraphJobStoreTests.Job("recent", memory: "mr", state: MemoryGraphJobState.Dead, updated: Start.AddDays(-6)));
        var reconciliation = new MemoryGraphReconciliationService(h.Jobs, h.Graph, h.Memories, h.Options, clock: h.Clock);

        Assert.Equal(1, await reconciliation.PurgeJobsAsync(default));
        Assert.Equal(1, await reconciliation.ReconcileTenantAsync("t1", default));

        Assert.NotNull(await h.Graph.GetMemoryAsync("t1", "u1", "m1", default));
        Assert.Null(await h.Graph.GetMemoryAsync("t1", "u1", "m2", default));
        Assert.NotNull(await h.Jobs.GetAsync("t1", "recent"));
        Assert.Null(await h.Jobs.GetAsync("t1", "old"));
    }

    private sealed class NoStoreResolver : IMemoryGraphStoreResolver
    {
        public ValueTask<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken) => ValueTask.FromResult<MemoryGraphStoreHandle?>(null);
    }

    private sealed class ThrowingResolver : IMemoryGraphStoreResolver
    {
        public ValueTask<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken) => throw new InvalidOperationException("down");
    }
}
