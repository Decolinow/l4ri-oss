using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Plans;

/// <summary>
/// Behavioral contract every <see cref="IWorkPlanStore"/> adapter must satisfy. Subclass and implement <see cref="CreateStoreAsync"/>;
/// return <c>null</c> when the backing infrastructure is not reachable so the tests skip. Each test uses its own tenant; the
/// cross-tenant listing is only asserted about the plans of that tenant.
/// </summary>
public abstract class WorkPlanStoreContractTests : IAsyncLifetime
{
    private IWorkPlanStore? _store;

    protected abstract Task<IWorkPlanStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IWorkPlanStore Store
    {
        get
        {
            if (_store is null)
            {
                Assert.Skip("The work plan store's backing infrastructure is not reachable.");
            }

            return _store!;
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static string NewTenant() => "tenant-" + Guid.NewGuid().ToString("N");

    private static PlanTask NewTask(string id, params string[] dependsOn)
        => new(id, "Title " + id, "Do it", PlanAssignee.Agent(Guid.NewGuid()))
        {
            DependsOn = dependsOn,
            DoneWhen = [DoneCheck.Artifact("A file", PlanArtifactKind.File)]
        };

    private static WorkPlan NewPlan(string tenant, string owner = "user-1", DateTimeOffset? createdAt = null)
        => new(WorkPlan.NewId(), tenant, owner, "Weekly plan", "Five posts", Guid.NewGuid(), createdAt ?? T0)
        {
            Tasks = [NewTask("t1"), NewTask("t2", "t1")],
            PermissionCeiling = ["lari.runs.execute"],
            InputOrigin = Lari.AI.Core.Voice.Domain.InputOrigin.VoiceTranscript,
            EstimatedUsd = 1.5m
        };

    private async Task<WorkPlan> CreateRunningAsync(string tenant, Guid runId)
    {
        var plan = await Store.CreateAsync(NewPlan(tenant).Submit(requiresApproval: false, T0), Ct);
        var next = plan.WithTask(plan.Tasks[0].StartRun(runId, T0), T0);
        return (await Store.TryUpdateAsync(next, plan.Version, Ct))!;
    }

    [Fact]
    public async Task CreateThenGet_RoundTripsThePlan()
    {
        var tenant = NewTenant();
        var created = await Store.CreateAsync(NewPlan(tenant), Ct);

        var read = await Store.GetAsync(tenant, created.Id, Ct);

        Assert.NotNull(read);
        Assert.Equal(1, read.Version);
        Assert.Equal("Five posts", read.Goal);
        Assert.Equal(["t1", "t2"], read.Tasks.Select(t => t.Id));
        Assert.Equal(["t1"], read.Tasks[1].DependsOn);
        Assert.Equal(DoneCheckKind.Artifact, read.Tasks[0].DoneWhen.Single().Kind);
        Assert.Equal(["lari.runs.execute"], read.PermissionCeiling);
        Assert.Equal(Lari.AI.Core.Voice.Domain.InputOrigin.VoiceTranscript, read.InputOrigin);
        Assert.Equal(1.5m, read.EstimatedUsd);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Store.CreateAsync(created, Ct));
    }

    [Fact]
    public async Task Update_IsACompareAndSetOnTheVersion()
    {
        var tenant = NewTenant();
        var plan = await Store.CreateAsync(NewPlan(tenant), Ct);

        var first = await Store.TryUpdateAsync(plan with { Title = "first" }, plan.Version, Ct);
        var second = await Store.TryUpdateAsync(plan with { Title = "second" }, plan.Version, Ct);

        Assert.Equal(2, first!.Version);
        Assert.Null(second);
        Assert.Equal("first", (await Store.GetAsync(tenant, plan.Id, Ct))!.Title);
    }

    [Fact]
    public async Task AnotherTenantSeesAndChangesNothing()
    {
        var tenant = NewTenant();
        var other = NewTenant();
        var runId = Guid.NewGuid();
        var plan = await CreateRunningAsync(tenant, runId);

        Assert.Null(await Store.GetAsync(other, plan.Id, Ct));
        Assert.Empty(await Store.ListAsync(new WorkPlanQuery(other), Ct));
        Assert.Null(await Store.FindByRunAsync(other, runId, Ct));
        Assert.Null(await Store.TryUpdateAsync(plan with { TenantId = other }, plan.Version, Ct));
        Assert.Null(await Store.AppendEventAsync(new PlanEvent(other, plan.Id, PlanEventKind.Edited, T0, "x"), Ct));
        Assert.Empty(await Store.ListEventsAsync(other, plan.Id, cancellationToken: Ct));
        Assert.False(await Store.TryAcquireLeaseAsync(other, plan.Id, "node", TimeSpan.FromMinutes(1), T0, Ct));
    }

    [Fact]
    public async Task List_FiltersAndPagesNewestFirst()
    {
        var tenant = NewTenant();
        var oldest = await Store.CreateAsync(NewPlan(tenant, createdAt: T0), Ct);
        var middle = await Store.CreateAsync(NewPlan(tenant, "user-2", T0.AddMinutes(1)), Ct);
        var newest = await Store.CreateAsync(NewPlan(tenant, createdAt: T0.AddMinutes(2)).Cancel("no", T0), Ct);

        var all = await Store.ListAsync(new WorkPlanQuery(tenant), Ct);
        var mine = await Store.ListAsync(new WorkPlanQuery(tenant) { OwnerUserId = "user-1", Limit = 1, Offset = 1 }, Ct);
        var cancelled = new WorkPlanQuery(tenant) { Statuses = [WorkPlanStatus.Cancelled] };

        Assert.Equal([newest.Id, middle.Id, oldest.Id], all.Select(p => p.Id));
        Assert.Equal([oldest.Id], mine.Select(p => p.Id));
        Assert.Equal([newest.Id], (await Store.ListAsync(cancelled, Ct)).Select(p => p.Id));
        Assert.Equal(1, await Store.CountAsync(cancelled, Ct));
    }

    [Fact]
    public async Task FindByRun_ReturnsTheTaskOfTheRun()
    {
        var tenant = NewTenant();
        var runId = Guid.NewGuid();
        var plan = await CreateRunningAsync(tenant, runId);

        var found = await Store.FindByRunAsync(tenant, runId, Ct);

        Assert.Equal(plan.Id, found!.Plan.Id);
        Assert.Equal("t1", found.Task.Id);
        Assert.Null(await Store.FindByRunAsync(tenant, Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Events_AreNumberedPerPlanAndReadInOrder()
    {
        var tenant = NewTenant();
        var a = await Store.CreateAsync(NewPlan(tenant), Ct);
        var b = await Store.CreateAsync(NewPlan(tenant), Ct);

        foreach (var text in new[] { "one", "two", "three" })
        {
            await Store.AppendEventAsync(new PlanEvent(tenant, a.Id, PlanEventKind.Edited, T0, text) { TaskId = "t1", Actor = "user-1" }, Ct);
        }

        var other = await Store.AppendEventAsync(new PlanEvent(tenant, b.Id, PlanEventKind.Created, T0, "b"), Ct);
        var after = await Store.ListEventsAsync(tenant, a.Id, afterSequence: 1, cancellationToken: Ct);

        Assert.Equal(1, other!.Sequence);
        Assert.Equal([2L, 3L], after.Select(e => e.Sequence));
        Assert.Equal(["two", "three"], after.Select(e => e.Summary));
        Assert.Equal(1, (await Store.GetAsync(tenant, a.Id, Ct))!.Version);
    }

    [Fact]
    public async Task Lease_IsExclusiveExpiresAndKeepsTheVersion()
    {
        var tenant = NewTenant();
        var plan = await CreateRunningAsync(tenant, Guid.NewGuid());
        var minute = TimeSpan.FromMinutes(1);

        Assert.True(await Store.TryAcquireLeaseAsync(tenant, plan.Id, "a", minute, T0, Ct));
        Assert.False(await Store.TryAcquireLeaseAsync(tenant, plan.Id, "b", minute, T0.AddSeconds(30), Ct));
        Assert.DoesNotContain((await Store.ListRunnableAsync(T0.AddSeconds(30), 1000, Ct)), r => r.PlanId == plan.Id);
        Assert.False(await Store.RenewLeaseAsync(tenant, plan.Id, "b", minute, T0, Ct));
        Assert.True(await Store.TryAcquireLeaseAsync(tenant, plan.Id, "b", minute, T0.AddMinutes(2), Ct));
        Assert.False(await Store.RenewLeaseAsync(tenant, plan.Id, "a", minute, T0.AddMinutes(2), Ct));
        await Store.ReleaseLeaseAsync(tenant, plan.Id, "b", Ct);
        Assert.Contains((await Store.ListRunnableAsync(T0.AddMinutes(2), 1000, Ct)), r => r.PlanId == plan.Id);
        Assert.Equal(plan.Version, (await Store.GetAsync(tenant, plan.Id, Ct))!.Version);
    }

    [Fact]
    public async Task Runnable_LeavesOutPlansWithNothingToDo()
    {
        var tenant = NewTenant();
        var waiting = await Store.CreateAsync(NewPlan(tenant).Submit(requiresApproval: true, T0), Ct);

        Assert.DoesNotContain((await Store.ListRunnableAsync(T0, 1000, Ct)), r => r.PlanId == waiting.Id);
    }

    [Fact]
    public async Task Retention_DeletesOnlyOldFinishedPlansWithTheirEvents()
    {
        var tenant = NewTenant();
        var old = await Store.CreateAsync(NewPlan(tenant).Cancel("no", T0), Ct);
        var recent = await Store.CreateAsync(NewPlan(tenant).Cancel("no", T0.AddDays(10)), Ct);
        var open = await Store.CreateAsync(NewPlan(tenant), Ct);
        await Store.AppendEventAsync(new PlanEvent(tenant, old.Id, PlanEventKind.Cancelled, T0, "x"), Ct);

        var deleted = await Store.DeleteFinishedBeforeAsync(tenant, T0.AddDays(1), 100, Ct);

        Assert.Equal(1, deleted);
        Assert.Null(await Store.GetAsync(tenant, old.Id, Ct));
        Assert.Empty(await Store.ListEventsAsync(tenant, old.Id, cancellationToken: Ct));
        Assert.NotNull(await Store.GetAsync(tenant, recent.Id, Ct));
        Assert.NotNull(await Store.GetAsync(tenant, open.Id, Ct));
    }

    [Fact]
    public async Task Anonymize_RemovesTheUserAndTheNotesOfTheirPlans()
    {
        var tenant = NewTenant();
        var plan = NewPlan(tenant, "gone");
        plan = plan.WithTask(plan.Tasks[0].AddNote("private", T0), T0);
        plan = await Store.CreateAsync(plan, Ct);
        await Store.AppendEventAsync(new PlanEvent(tenant, plan.Id, PlanEventKind.Created, T0, "x") { Actor = "gone" }, Ct);

        var changed = await Store.AnonymizeUserAsync(tenant, "gone", "deleted-user", Ct);
        var read = await Store.GetAsync(tenant, plan.Id, Ct);

        Assert.Equal(1, changed);
        Assert.Equal("deleted-user", read!.OwnerUserId);
        Assert.Empty(read.Tasks[0].Notes);
        Assert.True(read.Version > plan.Version);
        Assert.Equal("deleted-user", (await Store.ListEventsAsync(tenant, plan.Id, cancellationToken: Ct)).Single().Actor);
    }
}
