using System.Text.Json;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Plans;

/// <summary>
/// Durable <see cref="IWorkPlanStore"/> in the <c>work_plans</c> and <c>work_plan_events</c> collections. A plan document holds the plan
/// as JSON beside the fields that are filtered on; an update sets them when the stored version is the expected one, and never writes the
/// lease. Times used to order and compare are UTC ticks, so they are exact. The actor of an event is kept only in its own field, so
/// erasing a user leaves no copy in the JSON. No transaction is used (the bundled MongoDB is a single node).
/// </summary>
public sealed class MongoWorkPlanStore : IWorkPlanStore, IMongoCollectionMigration
{
    private const int AppendAttempts = 200;

    internal sealed class PlanDocument
    {
        public string Id { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public int Status { get; set; }
        public long Version { get; set; }
        public long CreatedTicks { get; set; }
        public long UpdatedTicks { get; set; }
        public long? FinishedTicks { get; set; }
        public bool NeedsScheduling { get; set; }
        public List<string> RunIds { get; set; } = [];
        public List<string> UserIds { get; set; } = [];
        public string? LeaseOwner { get; set; }
        public long LeaseExpiresTicks { get; set; }
        public string Json { get; set; } = string.Empty;
    }

    internal sealed class EventDocument
    {
        public string Id { get; set; } = string.Empty;
        public string PlanId { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public string? Actor { get; set; }
        public string Json { get; set; } = string.Empty;
    }

    private readonly IMongoCollection<PlanDocument> _plans;
    private readonly IMongoCollection<EventDocument> _events;

    /// <summary>Binds the store to its two collections of <paramref name="database"/>.</summary>
    public MongoWorkPlanStore(IMongoDatabase database)
    {
        _plans = database.GetCollection<PlanDocument>("work_plans");
        _events = database.GetCollection<EventDocument>("work_plan_events");
    }

    /// <inheritdoc />
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<PlanDocument>.IndexKeys;
        await _plans.Indexes.CreateManyAsync(
            [
                new(keys.Ascending(p => p.TenantId).Descending(p => p.CreatedTicks).Descending(p => p.Id), new() { Name = "ix_work_plans_tenant_created" }),
                new(keys.Ascending(p => p.TenantId).Ascending(p => p.OwnerUserId).Descending(p => p.CreatedTicks), new() { Name = "ix_work_plans_tenant_owner" }),
                new(keys.Ascending(p => p.TenantId).Ascending(p => p.Status).Ascending(p => p.UpdatedTicks), new() { Name = "ix_work_plans_tenant_status" }),
                new(keys.Ascending(p => p.NeedsScheduling).Ascending(p => p.UpdatedTicks), new() { Name = "ix_work_plans_runnable" }),
                new(keys.Ascending(p => p.TenantId).Ascending(p => p.FinishedTicks), new() { Name = "ix_work_plans_finished" }),
                new(keys.Ascending(p => p.TenantId).Ascending(p => p.RunIds), new() { Name = "ix_work_plans_runs" }),
                new(keys.Ascending(p => p.TenantId).Ascending(p => p.UserIds), new() { Name = "ix_work_plans_users" })
            ],
            cancellationToken).ConfigureAwait(false);
        var events = Builders<EventDocument>.IndexKeys;
        await _events.Indexes.CreateManyAsync(
            [
                new(events.Ascending(e => e.PlanId).Ascending(e => e.Sequence), new() { Unique = true, Name = "ux_work_plan_events_sequence" }),
                new(events.Ascending(e => e.TenantId).Ascending(e => e.Actor), new() { Name = "ix_work_plan_events_actor" })
            ],
            cancellationToken).ConfigureAwait(false);
    }

    private static WorkPlan ReadPlan(string json) => JsonSerializer.Deserialize<WorkPlan>(json)!;

    private static PlanDocument ToDocument(WorkPlan plan) => new()
    {
        Id = plan.Id,
        TenantId = plan.TenantId,
        OwnerUserId = plan.OwnerUserId,
        Status = (int)plan.Status,
        Version = plan.Version,
        CreatedTicks = plan.CreatedAt.UtcTicks,
        UpdatedTicks = plan.UpdatedAt.UtcTicks,
        FinishedTicks = plan.IsTerminal ? plan.FinishedAt?.UtcTicks : null,
        NeedsScheduling = plan.NeedsScheduling,
        RunIds = plan.Tasks.SelectMany(t => t.Attempts).SelectMany(a => a.RunIds).Distinct().Select(r => r.ToString("N")).ToList(),
        UserIds = [.. PlanUserData.UserIds(plan)],
        Json = JsonSerializer.Serialize(plan)
    };

    /// <inheritdoc />
    public async ValueTask<WorkPlan> CreateAsync(WorkPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var stored = plan with { Version = 1, Tasks = [.. plan.Tasks] };
        try
        {
            await _plans.InsertOneAsync(ToDocument(stored), null, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new InvalidOperationException($"A plan {plan.Id} already exists.", exception);
        }

        return stored;
    }

    /// <inheritdoc />
    public async ValueTask<WorkPlan?> GetAsync(string tenantId, string planId, CancellationToken cancellationToken = default)
    {
        var document = await _plans.Find(p => p.Id == planId && p.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return document is null ? null : ReadPlan(document.Json);
    }

    private static FilterDefinition<PlanDocument> Matching(WorkPlanQuery query)
    {
        var filter = Builders<PlanDocument>.Filter;
        var conditions = new List<FilterDefinition<PlanDocument>> { filter.Eq(p => p.TenantId, query.TenantId) };
        if (query.OwnerUserId is not null) conditions.Add(filter.Eq(p => p.OwnerUserId, query.OwnerUserId));
        if (query.Statuses is { Count: > 0 } statuses) conditions.Add(filter.In(p => p.Status, statuses.Select(s => (int)s)));
        return filter.And(conditions);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WorkPlan>> ListAsync(WorkPlanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var documents = await _plans.Find(Matching(query))
            .SortByDescending(p => p.CreatedTicks).ThenByDescending(p => p.Id)
            .Skip(Math.Max(0, query.Offset))
            .Limit(query.EffectiveLimit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(d => ReadPlan(d.Json)).ToList();
    }

    /// <inheritdoc />
    public async ValueTask<int> CountAsync(WorkPlanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return (int)await _plans.CountDocumentsAsync(Matching(query), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WorkPlan?> TryUpdateAsync(WorkPlan next, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var stored = next with { Version = expectedVersion + 1, Tasks = [.. next.Tasks] };
        var document = ToDocument(stored);
        var update = Builders<PlanDocument>.Update
            .Set(p => p.OwnerUserId, document.OwnerUserId)
            .Set(p => p.Status, document.Status)
            .Set(p => p.Version, document.Version)
            .Set(p => p.CreatedTicks, document.CreatedTicks)
            .Set(p => p.UpdatedTicks, document.UpdatedTicks)
            .Set(p => p.FinishedTicks, document.FinishedTicks)
            .Set(p => p.NeedsScheduling, document.NeedsScheduling)
            .Set(p => p.RunIds, document.RunIds)
            .Set(p => p.UserIds, document.UserIds)
            .Set(p => p.Json, document.Json);
        var result = await _plans.UpdateOneAsync(
            p => p.Id == next.Id && p.TenantId == next.TenantId && p.Version == expectedVersion,
            update, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1 ? stored : null;
    }

    /// <inheritdoc />
    public async ValueTask<PlanTaskRun?> FindByRunAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PlanDocument>.Filter;
        var document = await _plans
            .Find(filter.And(filter.Eq(p => p.TenantId, tenantId), filter.AnyEq(p => p.RunIds, runId.ToString("N"))))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (document is null) return null;
        var plan = ReadPlan(document.Json);
        var task = plan.Tasks.FirstOrDefault(t => t.Attempts.Any(a => a.RunIds.Contains(runId)));
        return task is null ? null : new PlanTaskRun(plan, task);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The sequence is the last one plus one, and a taken one is retried: a number is only used after the one before it is visible, so
    /// a reader that asks for what came after a sequence misses nothing.
    /// </remarks>
    public async ValueTask<PlanEvent?> AppendEventAsync(PlanEvent planEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planEvent);
        var exists = await _plans.Find(p => p.Id == planEvent.PlanId && p.TenantId == planEvent.TenantId)
            .Project(p => p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (exists is null) return null;

        for (var attempt = 0; attempt < AppendAttempts; attempt++)
        {
            var last = await _events.Find(e => e.PlanId == planEvent.PlanId)
                .SortByDescending(e => e.Sequence).Limit(1)
                .Project(e => e.Sequence).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var stored = planEvent with { Sequence = last + 1 };
            try
            {
                await _events.InsertOneAsync(
                    new EventDocument
                    {
                        Id = $"{stored.PlanId}:{stored.Sequence}",
                        PlanId = stored.PlanId,
                        TenantId = stored.TenantId,
                        Sequence = stored.Sequence,
                        Actor = stored.Actor,
                        Json = JsonSerializer.Serialize(stored with { Actor = null })
                    },
                    null, cancellationToken).ConfigureAwait(false);
                return stored;
            }
            catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                await Task.Delay(Random.Shared.Next(1, 10), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"The journal of plan '{planEvent.PlanId}' stayed busy.");
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<PlanEvent>> ListEventsAsync(
        string tenantId, string planId, long afterSequence = 0, int limit = PlanConstants.MaxEventPage, CancellationToken cancellationToken = default)
    {
        var documents = await _events.Find(e => e.PlanId == planId && e.TenantId == tenantId && e.Sequence > afterSequence)
            .SortBy(e => e.Sequence)
            .Limit(Math.Clamp(limit, 1, PlanConstants.MaxEventPage))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(d => JsonSerializer.Deserialize<PlanEvent>(d.Json)! with { Actor = d.Actor }).ToList();
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryAcquireLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PlanDocument>.Filter;
        var result = await _plans.UpdateOneAsync(
            filter.And(
                filter.Eq(p => p.Id, planId),
                filter.Eq(p => p.TenantId, tenantId),
                filter.Or(
                    filter.Eq(p => p.LeaseOwner, null),
                    filter.Eq(p => p.LeaseOwner, owner),
                    filter.Lte(p => p.LeaseExpiresTicks, now.UtcTicks))),
            Builders<PlanDocument>.Update.Set(p => p.LeaseOwner, owner).Set(p => p.LeaseExpiresTicks, (now + lease).UtcTicks),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RenewLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var result = await _plans.UpdateOneAsync(
            p => p.Id == planId && p.TenantId == tenantId && p.LeaseOwner == owner,
            Builders<PlanDocument>.Update.Set(p => p.LeaseExpiresTicks, (now + lease).UtcTicks),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseLeaseAsync(string tenantId, string planId, string owner, CancellationToken cancellationToken = default)
        => await _plans.UpdateOneAsync(
            p => p.Id == planId && p.TenantId == tenantId && p.LeaseOwner == owner,
            Builders<PlanDocument>.Update.Set(p => p.LeaseOwner, null),
            cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WorkPlanRef>> ListRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PlanDocument>.Filter;
        var documents = await _plans
            .Find(filter.And(
                filter.Eq(p => p.NeedsScheduling, true),
                filter.Or(filter.Eq(p => p.LeaseOwner, null), filter.Lte(p => p.LeaseExpiresTicks, now.UtcTicks))))
            .SortBy(p => p.UpdatedTicks).ThenBy(p => p.Id)
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(d => new WorkPlanRef(d.TenantId, d.Id)).ToList();
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteFinishedBeforeAsync(string tenantId, DateTimeOffset cutoff, int limit, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PlanDocument>.Filter;
        var ids = await _plans
            .Find(filter.And(filter.Eq(p => p.TenantId, tenantId), filter.Lt(p => p.FinishedTicks, (long?)cutoff.UtcTicks)))
            .SortBy(p => p.FinishedTicks)
            .Limit(Math.Max(1, limit))
            .Project(p => p.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0) return 0;

        // The journal goes first: a plan left behind by a crash is picked up by the next sweep, orphan events would not be.
        await _events.DeleteManyAsync(Builders<EventDocument>.Filter.In(e => e.PlanId, ids), cancellationToken).ConfigureAwait(false);
        var deleted = await _plans.DeleteManyAsync(filter.In(p => p.Id, ids), cancellationToken).ConfigureAwait(false);
        return (int)deleted.DeletedCount;
    }

    /// <inheritdoc />
    public async ValueTask<int> AnonymizeUserAsync(string tenantId, string userId, string replacement, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PlanDocument>.Filter;
        var named = await _plans.Find(filter.And(filter.Eq(p => p.TenantId, tenantId), filter.AnyEq(p => p.UserIds, userId)))
            .Project(p => p.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var acted = await _events.Find(e => e.TenantId == tenantId && e.Actor == userId)
            .Project(e => e.PlanId).ToListAsync(cancellationToken).ConfigureAwait(false);

        var changed = 0;
        foreach (var id in named.Concat(acted).Distinct(StringComparer.Ordinal))
        {
            // Retried until it wins the compare-and-set, or the plan is gone.
            while (await GetAsync(tenantId, id, cancellationToken).ConfigureAwait(false) is { } plan)
            {
                if (await TryUpdateAsync(PlanUserData.Erase(plan, userId, replacement), plan.Version, cancellationToken).ConfigureAwait(false) is null)
                {
                    continue;
                }

                changed++;
                break;
            }

            // The events go last: an interrupted erasure still finds the plan when it is repeated.
            await _events.UpdateManyAsync(
                e => e.PlanId == id && e.TenantId == tenantId && e.Actor == userId,
                Builders<EventDocument>.Update.Set(e => e.Actor, replacement),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }
}
