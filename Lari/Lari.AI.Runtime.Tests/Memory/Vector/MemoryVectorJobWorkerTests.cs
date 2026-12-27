using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Vector;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class MemoryVectorJobWorkerTests
{
    private const string Tenant = VectorTierHarness.Tenant;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeWriter : IMemoryVectorWriter
    {
        public List<(string MemoryId, MemoryEmbeddingProfile Profile)> Saved { get; } = [];

        public List<string> Deleted { get; } = [];

        public Func<UserMemory, MemoryEmbeddingProfile, Task>? OnSave { get; set; }

        public Task SaveToGenerationAsync(UserMemory memory, MemoryEmbeddingProfile profile, CancellationToken cancellationToken = default)
        {
            Saved.Add((memory.Id, profile));
            return OnSave?.Invoke(memory, profile) ?? Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        {
            Deleted.Add(memoryId);
            return Task.FromResult(true);
        }

        public List<(string UserId, int Generation)> GenerationsDeleted { get; } = [];

        public Task DeleteGenerationAsync(string tenantId, string userId, int generation, CancellationToken cancellationToken = default)
        {
            GenerationsDeleted.Add((userId, generation));
            return Task.CompletedTask;
        }
    }

    private sealed class Rig
    {
        public VectorTierHarness Harness { get; } = new();

        public FakeWriter Writer { get; } = new();

        public InMemoryFullTextMemoryBackend FullText { get; } = new();

        public InMemoryMemoryAuditStore Audit { get; } = new();

        public MemoryVectorJobOptions Options { get; } = new() { MaxAttempts = 3, BudgetMaxAttempts = 5 };

        public InMemoryTenantStore Tenants { get; } = new();

        public MemoryVectorJobWorker Worker { get; }

        public Rig(bool withWriter = true)
        {
            Worker = new MemoryVectorJobWorker(
                Harness.Jobs, Harness.Resolver, withWriter ? Writer : null, [FullText], Options, clock: Harness.Clock, audit: Audit, tenants: Tenants);
        }

        public async Task<UserMemory> SeedMemoryAsync(string id = "memory-1")
        {
            var memory = VectorTierHarness.Memory(id);
            await FullText.SaveAsync(memory, Ct);
            return memory;
        }

        public async Task EnqueueAsync(string memoryId = "memory-1", int generation = 0, MemoryVectorJobKind kind = MemoryVectorJobKind.Write)
        {
            var now = Harness.Clock.GetUtcNow();
            await Harness.Jobs.EnqueueAsync(
                new MemoryVectorJob(
                    MemoryVectorJob.BuildId(Tenant, memoryId, generation), Tenant, "user-1", memoryId, generation, kind,
                    MemoryVectorJobState.Pending, 0, now, now, now) { Reason = "provider_error", SessionId = "session-1", RunId = "run-1" },
                Ct);
        }

        public async Task<MemoryVectorJob> JobAsync(string memoryId = "memory-1", int generation = 0)
            => (await Harness.Jobs.GetAsync(Tenant, MemoryVectorJob.BuildId(Tenant, memoryId, generation), Ct))!;
    }

    [Fact]
    public async Task AJobOfASuspendedTenantWaitsWithoutSpendingAttempts_AndRunsWhenTheTenantIsActiveAgain()
    {
        var rig = new Rig();
        var now = rig.Harness.Clock.GetUtcNow();
        var tenant = await rig.Tenants.CreateAsync(new Tenant(Tenant, Tenant, TenantStatus.Active, false, now, now), Ct);
        await rig.Tenants.UpdateAsync(tenant with { Status = TenantStatus.Suspended }, Ct);
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();

        await rig.Worker.RunOnceAsync(Ct);

        Assert.Empty(rig.Writer.Saved);
        var held = await rig.JobAsync();
        Assert.Equal((MemoryVectorJobState.Pending, 0), (held.State, held.Attempts));
        Assert.True(held.NextAttemptAt > now);

        await rig.Tenants.UpdateAsync(tenant, Ct);
        rig.Harness.Clock.Advance(held.NextAttemptAt - now);
        await rig.Worker.RunOnceAsync(Ct);

        Assert.Single(rig.Writer.Saved);
        Assert.Equal(MemoryVectorJobState.Done, (await rig.JobAsync()).State);
    }

    [Fact]
    public async Task ASuccessfulJobIsDoneAndWritesWithTheActiveProfile()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();

        var processed = await rig.Worker.RunOnceAsync(Ct);

        Assert.Equal(1, processed);
        var job = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Done, job.State);
        Assert.Equal(1, job.Attempts);
        Assert.Null(job.ErrorCode);
        var saved = Assert.Single(rig.Writer.Saved);
        Assert.Equal("memory-1", saved.MemoryId);
        Assert.Equal(0, saved.Profile.Generation);
        // The first vector write of a tenant records its profile.
        Assert.NotNull((await rig.Harness.States.GetAsync(Tenant, Ct))?.Active);
    }

    [Fact]
    public async Task AWriteThatArrivesLateIsRecordedOnTheMemory()
    {
        var rig = new Rig();
        var memory = await rig.SeedMemoryAsync();
        // Saved while no embedding could be made: the audit entry lists the full-text tier only.
        await rig.Audit.RecordAsync(
            new MemoryAuditEntry(Guid.CreateVersion7(), Tenant, "user-1", MemoryAuditAction.Write, memory.Content, memory.CreatedAt)
            {
                MemoryId = memory.Id,
                Tiers = [MemoryTierKind.FullText]
            },
            Ct);
        await rig.EnqueueAsync();

        await rig.Worker.RunOnceAsync(Ct);

        var entry = await rig.Audit.GetWriteEntryAsync(Tenant, memory.Id, Ct);
        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], entry!.Tiers);
    }

    [Fact]
    public async Task AProviderErrorRetriesWithAnExponentialBackoff()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();
        rig.Writer.OnSave = (_, _) => throw new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.ProviderError);
        var start = rig.Harness.Clock.GetUtcNow();

        await rig.Worker.RunOnceAsync(Ct);
        var first = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Failed, first.State);
        Assert.Equal(1, first.Attempts);
        Assert.Equal("provider_error", first.ErrorCode);
        Assert.Equal(start + TimeSpan.FromSeconds(30), first.NextAttemptAt);

        // Not due yet: nothing is claimed.
        Assert.Equal(0, await rig.Worker.RunOnceAsync(Ct));

        rig.Harness.Clock.Advance(TimeSpan.FromSeconds(31));
        var secondStart = rig.Harness.Clock.GetUtcNow();
        await rig.Worker.RunOnceAsync(Ct);
        var second = await rig.JobAsync();
        Assert.Equal(2, second.Attempts);
        Assert.Equal(secondStart + TimeSpan.FromSeconds(60), second.NextAttemptAt);
    }

    [Fact]
    public async Task AJobIsDeadAfterTheMaximumAttemptsAndStoresOnlyTheCode()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();
        rig.Writer.OnSave = (_, _) => throw new InvalidOperationException("provider echo: the user likes SECRET-MEMORY-TEXT");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await rig.Worker.RunOnceAsync(Ct);
            rig.Harness.Clock.Advance(TimeSpan.FromHours(2));
        }

        var job = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Dead, job.State);
        Assert.Equal(3, job.Attempts);
        Assert.Equal("provider_error", job.ErrorCode);
        Assert.DoesNotContain("SECRET-MEMORY-TEXT", job.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("provider echo", job.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABudgetBlockReschedulesWithoutSpendingTheNormalAttempts()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();
        rig.Writer.OnSave = (_, _) => throw new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.BudgetBlocked);

        // MaxAttempts is 3, but a used-up budget is not a fault: it takes the generous cap (5) before the job is dead.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            await rig.Worker.RunOnceAsync(Ct);
            rig.Harness.Clock.Advance(TimeSpan.FromHours(2));
        }

        var job = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Failed, job.State);
        Assert.Equal("budget_blocked", job.ErrorCode);
        Assert.Equal(4, job.Attempts);

        await rig.Worker.RunOnceAsync(Ct);
        Assert.Equal(MemoryVectorJobState.Dead, (await rig.JobAsync()).State);
    }

    [Fact]
    public async Task AConfigurationErrorIsDeadAtOnce()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();
        rig.Writer.OnSave = (_, _) => throw new EmbeddingDimensionMismatchException(5, 3);

        await rig.Worker.RunOnceAsync(Ct);

        var job = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Dead, job.State);
        Assert.Equal("dimension_mismatch", job.ErrorCode);
        Assert.Equal(1, job.Attempts);
    }

    [Fact]
    public async Task AModuleThatIsNotEnabledIsDeadAtOnce()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();
        rig.Writer.OnSave = (_, _) => throw new ModuleNotEnabledException("embed-a", Tenant);

        await rig.Worker.RunOnceAsync(Ct);

        var job = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Dead, job.State);
        Assert.Equal("module_not_enabled", job.ErrorCode);
    }

    [Fact]
    public async Task AMemoryErasedBeforeTheJobRunsEndsTheJobAndRemovesAnyPoint()
    {
        var rig = new Rig();
        await rig.EnqueueAsync("gone");

        await rig.Worker.RunOnceAsync(Ct);

        Assert.Equal(MemoryVectorJobState.Done, (await rig.JobAsync("gone")).State);
        Assert.Empty(rig.Writer.Saved);
        Assert.Equal(["gone"], rig.Writer.Deleted);
    }

    [Fact]
    public async Task AMemoryErasedWhileItIsEmbeddedHasItsPointDeletedAgain()
    {
        var rig = new Rig();
        var memory = await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();
        rig.Writer.OnSave = async (m, _) => await rig.FullText.DeleteAsync(m.TenantId, m.UserId, m.Id, Ct);

        await rig.Worker.RunOnceAsync(Ct);

        Assert.Single(rig.Writer.Saved);
        Assert.Equal([memory.Id], rig.Writer.Deleted);
        var job = await rig.JobAsync();
        Assert.Equal(MemoryVectorJobState.Done, job.State);
    }

    [Fact]
    public async Task AJobOfAnObsoleteGenerationIsSkipped()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        await rig.Harness.SetStateAsync(new MemoryEmbeddingProfile(null, null, 4, 2));
        await rig.EnqueueAsync(generation: 1, kind: MemoryVectorJobKind.Reindex);

        await rig.Worker.RunOnceAsync(Ct);

        Assert.Equal(MemoryVectorJobState.Done, (await rig.JobAsync(generation: 1)).State);
        Assert.Empty(rig.Writer.Saved);
    }

    [Fact]
    public async Task AJobOfTheTargetGenerationOfARunningReindexUsesTheTargetProfile()
    {
        var rig = new Rig();
        await rig.SeedMemoryAsync();
        var target = new MemoryEmbeddingProfile("embed-b", "model-b", 8, 1);
        await rig.Harness.SetStateAsync(
            new MemoryEmbeddingProfile(null, null, 4, 0), VectorTierHarness.RunningRun(target, rig.Harness.Clock.GetUtcNow()));
        await rig.EnqueueAsync(generation: 1, kind: MemoryVectorJobKind.Reindex);

        await rig.Worker.RunOnceAsync(Ct);

        Assert.Equal(target, Assert.Single(rig.Writer.Saved).Profile);
        Assert.Equal(MemoryVectorJobState.Done, (await rig.JobAsync(generation: 1)).State);
    }

    [Fact]
    public async Task ThePurgeRemovesDeadJobsAfterSevenDaysAndDoneJobsAfterOne()
    {
        var rig = new Rig();
        var now = rig.Harness.Clock.GetUtcNow();
        async Task Add(string id, MemoryVectorJobState state, TimeSpan age)
            => await rig.Harness.Jobs.EnqueueAsync(
                new MemoryVectorJob(
                    MemoryVectorJob.BuildId(Tenant, id, 0), Tenant, "user-1", id, 0, MemoryVectorJobKind.Write, state, 1,
                    now - age, now - age, now - age),
                Ct);

        await Add("dead-old", MemoryVectorJobState.Dead, TimeSpan.FromDays(7) + TimeSpan.FromHours(1));
        await Add("dead-new", MemoryVectorJobState.Dead, TimeSpan.FromDays(6));
        await Add("done-old", MemoryVectorJobState.Done, TimeSpan.FromDays(1) + TimeSpan.FromHours(1));
        await Add("done-new", MemoryVectorJobState.Done, TimeSpan.FromHours(2));

        await rig.Worker.RunOnceAsync(Ct);

        var left = (await rig.Harness.Jobs.ListAsync(Tenant, null, null, null, 50, 0, Ct)).Select(job => job.MemoryId).Order().ToArray();
        Assert.Equal(["dead-new", "done-new"], left);
        Assert.Equal(TimeSpan.FromDays(7), MemoryVectorJobRetention.Dead);
        Assert.Equal(TimeSpan.FromDays(1), MemoryVectorJobRetention.Done);
    }

    [Fact]
    public async Task WithoutAVectorTierTheWorkerLeavesTheQueueAlone()
    {
        var rig = new Rig(withWriter: false);
        await rig.SeedMemoryAsync();
        await rig.EnqueueAsync();

        Assert.Equal(0, await rig.Worker.RunOnceAsync(Ct));

        Assert.Equal(MemoryVectorJobState.Pending, (await rig.JobAsync()).State);
    }

    [Fact]
    public async Task TheOptionsAreValidatedAtStart()
    {
        await Task.CompletedTask;
        var options = new MemoryVectorJobOptions();
        options.Validate();
        Assert.True(options.Enabled);
        Assert.Equal(8, options.MaxAttempts);
        Assert.Equal(TimeSpan.FromDays(7), options.DeadRetention);
        Assert.Equal(TimeSpan.FromDays(1), options.DoneRetention);
        Assert.Throws<InvalidOperationException>(() => new MemoryVectorJobOptions { BatchSize = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new MemoryVectorJobOptions { PollInterval = TimeSpan.Zero }.Validate());
    }
}
