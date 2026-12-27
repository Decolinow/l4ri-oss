using Lari.AI.Core.Identity.Ports;
using System.Text.RegularExpressions;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.BackgroundActions;

/// <summary>
/// Durable <see cref="IBackgroundActionStore"/> in the <c>background_actions</c> collection. The record is the document (its <c>Id</c> is
/// <c>_id</c>). Every update is a replace guarded by the stored <c>Version</c>, so two replicas that race for one action cannot both
/// win; the unique index on (tenant, idempotency key) is what makes a replayed tool call return the same action.
/// </summary>
public sealed class MongoBackgroundActionStore : IBackgroundActionStore, IMongoCollectionMigration
{
    private const string CollectionName = "background_actions";
    private const string GateCollectionName = "background_action_gates";
    private static readonly TimeSpan GateLease = TimeSpan.FromSeconds(5);
    // Longer than the lease, so a crashed holder delays the callers behind it instead of failing them, and parallel creations queue.
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(15);
    private readonly IMongoCollection<BackgroundAction> _actions;
    private readonly IMongoCollection<BsonDocument> _gates;

    /// <summary>Binds the store to the <c>background_actions</c> collection and the <c>background_action_gates</c> collection (per-tenant admission gate) of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoBackgroundActionStore(IMongoDatabase database)
    {
        _actions = database.GetCollection<BackgroundAction>(CollectionName);
        _gates = database.GetCollection<BsonDocument>(GateCollectionName);
    }

    private readonly IUserAccessStore? _users;

    /// <summary>Binds a store that also keeps the display names the people have in <paramref name="users"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    /// <param name="users">Where the display names are read from.</param>
    public MongoBackgroundActionStore(IMongoDatabase database, IUserAccessStore users) : this(database) => _users = users;

    /// <inheritdoc/>
    public async ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<BackgroundAction>.Filter;
        var update = Builders<BackgroundAction>.Update;
        var requested = await _actions.UpdateManyAsync(
            filter.Eq(a => a.TenantId, tenantId) & filter.Eq(a => a.UserId, userId) & filter.Ne(a => a.UserName, null),
            update.Set(a => a.UserName, null), cancellationToken: cancellationToken).ConfigureAwait(false);
        var decided = await _actions.UpdateManyAsync(
            filter.Eq(a => a.TenantId, tenantId) & filter.Eq(a => a.DecidedBy, userId) & filter.Ne(a => a.DecidedByName, null),
            update.Set(a => a.DecidedByName, null), cancellationToken: cancellationToken).ConfigureAwait(false);
        return requested.ModifiedCount + decided.ModifiedCount;
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique (tenant, idempotency key) index plus the listing, claim, lease, expiry, oldest-pending and retention indexes on <c>background_actions</c>, and a TTL index on the gate documents' <c>expiresAt</c>.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<BackgroundAction>.IndexKeys;
        await _actions.Indexes.CreateManyAsync(
            [
                // A tool call is recorded once per tenant: the replay of a model round returns the same action.
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.TenantId).Ascending(a => a.IdempotencyKey),
                    new CreateIndexOptions { Unique = true, Name = "ux_background_actions_idempotency" }),
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.TenantId).Ascending(a => a.Status).Descending(a => a.RequestedAt),
                    new CreateIndexOptions { Name = "ix_background_actions_tenant_status" }),
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.TenantId).Ascending(a => a.AgentId).Ascending(a => a.UserId).Descending(a => a.RequestedAt),
                    new CreateIndexOptions { Name = "ix_background_actions_tenant_agent_user" }),
                // The executor's queue, the crash recovery sweep, the pending expiry and the retention sweep.
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.Status).Ascending(a => a.NextAttemptAt),
                    new CreateIndexOptions { Name = "ix_background_actions_claimable" }),
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.Status).Ascending(a => a.LeaseExpiresAt),
                    new CreateIndexOptions { Name = "ix_background_actions_lease" }),
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.Status).Ascending(a => a.ExpiresAt),
                    new CreateIndexOptions { Name = "ix_background_actions_expiry" }),
                // The age of the oldest pending action (an index-ordered read of one row).
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.Status).Ascending(a => a.RequestedAt),
                    new CreateIndexOptions { Name = "ix_background_actions_status_requested" }),
                new CreateIndexModel<BackgroundAction>(
                    keys.Ascending(a => a.RetainUntil),
                    new CreateIndexOptions { Name = "ix_background_actions_retention" })
            ],
            cancellationToken);

        // The per-tenant gate of CreateWithinLimitsAsync: a document per tenant with a lease; the TTL index only removes lapsed ones.
        await _gates.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero, Name = "ix_background_action_gates_expiry" }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts and inserts inside a per-tenant gate: the bundled MongoDB is a single node without a replica set, so there are no
    /// multi-document transactions. The gate is a document <c>{ _id: tenant, token, expiresAt }</c> taken by a conditional upsert (free or
    /// lapsed), retried with jitter for up to fifteen seconds and leased for five, so a crashed holder blocks the tenant for at most the lease.
    /// </summary>
    public async ValueTask<BackgroundActionAdmission> CreateWithinLimitsAsync(
        BackgroundAction action, BackgroundActionLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(limits);
        var token = Guid.NewGuid().ToString("N");
        await AcquireGateAsync(action.TenantId, token, cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await _actions
                .Find(a => a.TenantId == action.TenantId && a.IdempotencyKey == action.IdempotencyKey)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return new BackgroundActionAdmission(existing, false, BackgroundActionLimit.None);
            }

            var filter = Builders<BackgroundAction>.Filter;
            if (await CountAsync(filter.And(
                    filter.Eq(a => a.TenantId, action.TenantId), filter.Eq(a => a.UserId, action.UserId),
                    filter.In(a => a.Status, limits.ActiveStatuses))) >= limits.MaxActivePerUser)
            {
                return new BackgroundActionAdmission(action, false, BackgroundActionLimit.ActivePerUser);
            }

            if (await CountAsync(filter.And(
                    filter.Eq(a => a.TenantId, action.TenantId), filter.In(a => a.Status, limits.ActiveStatuses))) >= limits.MaxActivePerTenant)
            {
                return new BackgroundActionAdmission(action, false, BackgroundActionLimit.ActivePerTenant);
            }

            if (limits.MaxPendingPerUser is { } maxPending
                && await CountAsync(filter.And(
                    filter.Eq(a => a.TenantId, action.TenantId), filter.Eq(a => a.UserId, action.UserId),
                    filter.Eq(a => a.Status, BackgroundActionStatus.PendingApproval))) >= maxPending)
            {
                return new BackgroundActionAdmission(action, false, BackgroundActionLimit.PendingPerUser);
            }

            action = await action.WithActorNamesAsync(_users, cancellationToken).ConfigureAwait(false);
        var stored = Canonical(action) with { Version = 1 };
            await _actions.InsertOneAsync(stored, null, cancellationToken).ConfigureAwait(false);
            return new BackgroundActionAdmission(stored, true, BackgroundActionLimit.None);
        }
        finally
        {
            // Release only our own lease; a lapsed one may already belong to someone else.
            await _gates.DeleteOneAsync(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("_id", action.TenantId),
                    Builders<BsonDocument>.Filter.Eq("token", token)),
                CancellationToken.None).ConfigureAwait(false);
        }

        async Task<long> CountAsync(FilterDefinition<BackgroundAction> countFilter)
            => await _actions.CountDocumentsAsync(countFilter, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task AcquireGateAsync(string tenantId, string token, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + GateWait;
        while (true)
        {
            var now = DateTime.UtcNow;
            try
            {
                await _gates.FindOneAndUpdateAsync(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("_id", tenantId),
                        Builders<BsonDocument>.Filter.Lt("expiresAt", now)),
                    Builders<BsonDocument>.Update.Set("token", token).Set("expiresAt", now + GateLease),
                    new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true },
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (MongoCommandException exception) when (exception.Code == 11000)
            {
                // The gate is held (the upsert collided with the live document): wait and retry.
            }
            catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"The background action gate of tenant '{tenantId}' stayed busy for {GateWait.TotalSeconds:0} seconds.");
            }

            await Task.Delay(Random.Shared.Next(5, 25), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Inserts the action with <c>Version</c> 1 and timestamps normalized to UTC. When the unique (tenant, idempotency key) index rejects it, the existing action is returned with <c>Created</c> false; a duplicate id with no matching idempotency key is rethrown.</remarks>
    public async ValueTask<(BackgroundAction Action, bool Created)> CreateIfAbsentAsync(
        BackgroundAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        action = await action.WithActorNamesAsync(_users, cancellationToken).ConfigureAwait(false);
        var stored = Canonical(action) with { Version = 1 };
        try
        {
            await _actions.InsertOneAsync(stored, null, cancellationToken).ConfigureAwait(false);
            return (stored, true);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await _actions
                .Find(a => a.TenantId == action.TenantId && a.IdempotencyKey == action.IdempotencyKey)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                throw; // A duplicate id, not a duplicate call: nothing to return.
            }

            return (existing, false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Matches on both action id and tenant, so another tenant's action is never returned.</remarks>
    public async ValueTask<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default)
        => await _actions.Find(a => a.Id == actionId && a.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>Returns 0 without querying when <paramref name="statuses"/> is empty.</remarks>
    public async ValueTask<int> CountByStatusAsync(string tenantId, IReadOnlyList<BackgroundActionStatus> statuses, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        if (statuses.Count == 0) return 0;
        var filter = Builders<BackgroundAction>.Filter.And(
            Builders<BackgroundAction>.Filter.Eq(a => a.TenantId, tenantId),
            Builders<BackgroundAction>.Filter.In(a => a.Status, statuses));
        return (int)await _actions.CountDocumentsAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Newest first by request time then id; filters by tenant and the optional user, agent, run, session, tool name (case-insensitive exact match), statuses, since and cursor; the offset is clamped at 0.</remarks>
    public async ValueTask<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await _actions.Find(ListFilter(query))
            .SortByDescending(a => a.RequestedAt).ThenByDescending(a => a.Id)
            .Skip(Math.Max(0, query.Offset))
            .Limit(query.EffectiveLimit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // Every DateTimeOffset is stored (and rendered into a filter) as UTC by UtcDateTimeOffsetSerializer, which LariMongoSerialization registers
    // for the whole persistence package; see its remarks for why that makes a bound or a cursor tie exact. This store also converts by hand
    // (Canonical, Utc), so it stays exact when a host switches the serializer off (LariMongoSerializationOptions.StoreDateTimeOffsetAsUtc).
    // Documents written before the serializer may still carry another offset; they read back as their instant and are ordered by it, and
    // LariMongoDateNormalization makes them exact on a bound as well.
    internal static FilterDefinition<BackgroundAction> ListFilter(BackgroundActionQuery query)
    {
        var filter = Builders<BackgroundAction>.Filter;
        var conditions = new List<FilterDefinition<BackgroundAction>> { filter.Eq(a => a.TenantId, query.TenantId) };
        if (query.UserId is not null) conditions.Add(filter.Eq(a => a.UserId, query.UserId));
        if (query.AgentId is { } agentId) conditions.Add(filter.Eq(a => a.AgentId, agentId));
        if (query.RunId is { } runId) conditions.Add(filter.Eq(a => a.RunId, runId));
        if (query.SessionId is not null) conditions.Add(filter.Eq(a => a.SessionId, query.SessionId));
        if (query.ToolNameFilter is { } toolName)
        {
            conditions.Add(filter.Regex(a => a.ToolName, new BsonRegularExpression("^" + Regex.Escape(toolName) + "$", "i")));
        }

        if (query.Statuses is { Count: > 0 } statuses) conditions.Add(filter.In(a => a.Status, statuses));
        if (query.Since is { } since) conditions.Add(filter.Gte(a => a.RequestedAt, Utc(since)));
        if (BackgroundActionCursor.TryDecode(query.Cursor, out var cursorAt, out var cursorId))
        {
            conditions.Add(filter.Or(
                filter.Lt(a => a.RequestedAt, Utc(cursorAt)),
                filter.And(filter.Eq(a => a.RequestedAt, Utc(cursorAt)), filter.Lt(a => a.Id, cursorId))));
        }

        return filter.And(conditions);
    }

    internal static FilterDefinition<BackgroundAction> ClaimableFilter(DateTimeOffset now)
    {
        var filter = Builders<BackgroundAction>.Filter;
        return filter.And(
            filter.Eq(a => a.Status, BackgroundActionStatus.Approved),
            filter.Or(
                filter.Eq(a => a.NextAttemptAt, (DateTimeOffset?)null),
                filter.Lte(a => a.NextAttemptAt, (DateTimeOffset?)Utc(now))));
    }

    internal static FilterDefinition<BackgroundAction> StaleRunningFilter(DateTimeOffset now)
    {
        var filter = Builders<BackgroundAction>.Filter;
        return filter.And(
            filter.Eq(a => a.Status, BackgroundActionStatus.Running),
            filter.Lt(a => a.LeaseExpiresAt, (DateTimeOffset?)Utc(now)));
    }

    internal static FilterDefinition<BackgroundAction> ExpiredPendingFilter(DateTimeOffset now)
    {
        var filter = Builders<BackgroundAction>.Filter;
        return filter.And(
            filter.Eq(a => a.Status, BackgroundActionStatus.PendingApproval),
            filter.Lte(a => a.ExpiresAt, Utc(now)));
    }

    internal static FilterDefinition<BackgroundAction> RetentionExpiredFilter(DateTimeOffset now)
        => Builders<BackgroundAction>.Filter.Lte(a => a.RetainUntil, (DateTimeOffset?)Utc(now));

    private static DateTimeOffset Utc(DateTimeOffset value) => value.ToUniversalTime();

    private static DateTimeOffset? Utc(DateTimeOffset? value) => value?.ToUniversalTime();

    /// <summary>The action with every timestamp expressed in UTC, the one form MongoDB compares exactly (see the note above <see cref="ListFilter"/>).</summary>
    internal static BackgroundAction Canonical(BackgroundAction action) => action with
    {
        RequestedAt = Utc(action.RequestedAt),
        ExpiresAt = Utc(action.ExpiresAt),
        DecidedAt = Utc(action.DecidedAt),
        StartedAt = Utc(action.StartedAt),
        FinishedAt = Utc(action.FinishedAt),
        NextAttemptAt = Utc(action.NextAttemptAt),
        LeaseExpiresAt = Utc(action.LeaseExpiresAt),
        RetainUntil = Utc(action.RetainUntil)
    };

    /// <inheritdoc/>
    /// <remarks>Optimistic replace guarded by the stored <c>Version</c>: it writes <c>Version = expectedVersion + 1</c> and returns the stored action, or <see langword="null"/> when no document with that id, tenant and version exists.</remarks>
    public async ValueTask<BackgroundAction?> TryUpdateAsync(BackgroundAction next, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        next = await next.WithActorNamesAsync(_users, cancellationToken).ConfigureAwait(false);
        var stored = Canonical(next) with { Version = expectedVersion + 1 };
        var result = await _actions.ReplaceOneAsync(
            a => a.Id == next.Id && a.TenantId == next.TenantId && a.Version == expectedVersion,
            stored,
            new ReplaceOptions { IsUpsert = false },
            cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1 ? stored : null;
    }

    // The claim order (BackgroundActionOrdering: the time the action became due, which is the retry time, else the decision, else the
    // request, then the id) is not one sortable field, so it is applied here, on the claimable actions the filter returns (a queue the
    // executor drains; the cap only bounds a pathological backlog, which is then drained in several passes).
    internal const int ClaimableScanCap = 5_000;

    /// <inheritdoc/>
    /// <remarks>Selects approved actions whose retry time is unset or due, scanning at most <see cref="ClaimableScanCap"/> (or <paramref name="limit"/> when larger) candidates and ordering them in memory by <see cref="BackgroundActionOrdering"/>.</remarks>
    public async ValueTask<IReadOnlyList<BackgroundAction>> ListClaimableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        var candidates = await _actions.Find(ClaimableFilter(now))
            .Limit(Math.Max(ClaimableScanCap, limit))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return BackgroundActionOrdering.ClaimOrder(candidates).Take(Math.Max(1, limit)).ToList();
    }

    /// <inheritdoc/>
    /// <remarks>Running actions whose lease expired before <paramref name="now"/>, oldest lease first; <paramref name="limit"/> is raised to at least 1.</remarks>
    public async ValueTask<IReadOnlyList<BackgroundAction>> ListStaleRunningAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => await _actions.Find(StaleRunningFilter(now))
            .SortBy(a => a.LeaseExpiresAt)
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>Pending-approval actions whose expiry is at or before <paramref name="now"/>, oldest expiry first; <paramref name="limit"/> is raised to at least 1.</remarks>
    public async ValueTask<IReadOnlyList<BackgroundAction>> ListExpiredPendingAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => await _actions.Find(ExpiredPendingFilter(now))
            .SortBy(a => a.ExpiresAt)
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>Request time of the oldest pending-approval action, read through the status/requested index; <see langword="null"/> when none.</remarks>
    public async ValueTask<DateTimeOffset?> GetOldestPendingAsync(CancellationToken cancellationToken = default)
    {
        var requested = await _actions.Find(Builders<BackgroundAction>.Filter.Eq(a => a.Status, BackgroundActionStatus.PendingApproval))
            .SortBy(a => a.RequestedAt)
            .Limit(1)
            .Project(a => a.RequestedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return requested.Count == 0 ? null : requested[0];
    }

    /// <inheritdoc/>
    /// <remarks>Finds up to <paramref name="limit"/> (at least 1) ids whose retention time has passed, oldest first, then deletes them in one call; returns the number deleted.</remarks>
    public async ValueTask<int> DeleteRetentionExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        var ids = await _actions.Find(RetentionExpiredFilter(now))
            .SortBy(a => a.RetainUntil)
            .Limit(Math.Max(1, limit))
            .Project(a => a.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return 0;
        }

        var deleted = await _actions.DeleteManyAsync(Builders<BackgroundAction>.Filter.In(a => a.Id, ids), cancellationToken).ConfigureAwait(false);
        return (int)deleted.DeletedCount;
    }
}
