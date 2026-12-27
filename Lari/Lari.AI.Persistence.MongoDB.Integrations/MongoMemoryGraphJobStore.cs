using Lari.AI.Core.Memory.Graph;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// MongoDB <see cref="IMemoryGraphJobStore"/> (collection <c>memory_graph_jobs</c>): one document per extraction job with the state,
/// the lease and the schedule on indexed fields. A claim is one atomic <c>findOneAndUpdate</c> per job, so replicas never take the
/// same job; an expired lease is claimed again. The documents hold ids, counts and error codes, never memory text.
/// </summary>
public sealed class MongoMemoryGraphJobStore : IMemoryGraphJobStore, IMongoCollectionMigration
{
    private static readonly string[] Retryable =
        [nameof(MemoryGraphJobState.Failed), nameof(MemoryGraphJobState.Dead), nameof(MemoryGraphJobState.SkippedBudget), nameof(MemoryGraphJobState.SkippedDisabled)];

    private readonly IMongoCollection<JobDocument> _jobs;

    /// <summary>Binds the <c>memory_graph_jobs</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the graph job collection.</param>
    public MongoMemoryGraphJobStore(IMongoDatabase database)
    {
        _jobs = database.GetCollection<JobDocument>("memory_graph_jobs");
    }

    /// <summary>
    /// Creates the job indexes: <c>ix_mgj_due</c> <c>(State, NextAttemptAt)</c> for claims, <c>ix_mgj_memory</c> <c>(TenantId, MemoryId)</c>,
    /// <c>ix_mgj_user</c> <c>(TenantId, UserId, UpdatedAt desc)</c> for listings and <c>ix_mgj_purge</c> <c>(State, UpdatedAt)</c> for the retention purge.
    /// </summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<JobDocument>.IndexKeys;
        await _jobs.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<JobDocument>(keys.Ascending(j => j.State).Ascending(j => j.NextAttemptAt), new CreateIndexOptions { Name = "ix_mgj_due" }),
                new CreateIndexModel<JobDocument>(keys.Ascending(j => j.TenantId).Ascending(j => j.MemoryId), new CreateIndexOptions { Name = "ix_mgj_memory" }),
                new CreateIndexModel<JobDocument>(keys.Ascending(j => j.TenantId).Ascending(j => j.UserId).Descending(j => j.UpdatedAt), new CreateIndexOptions { Name = "ix_mgj_user" }),
                new CreateIndexModel<JobDocument>(keys.Ascending(j => j.State).Ascending(j => j.UpdatedAt), new CreateIndexOptions { Name = "ix_mgj_purge" })
            ],
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The document key is the tenant id and job id. When a document with that key already exists, it is replaced only if its state is
    /// <c>Failed</c>, <c>Dead</c>, <c>SkippedBudget</c> or <c>SkippedDisabled</c>; any other job is left untouched.
    /// </remarks>
    public async ValueTask EnqueueAsync(MemoryGraphJob job, CancellationToken cancellationToken = default)
    {
        var document = JobDocument.From(job);
        try
        {
            await _jobs.InsertOneAsync(document, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // A job of the same key that is failed, dead or skipped starts again; a live one is kept as it is.
            await _jobs.ReplaceOneAsync(
                Builders<JobDocument>.Filter.Eq(j => j.Key, document.Key) & Builders<JobDocument>.Filter.In(j => j.State, Retryable),
                document,
                cancellationToken: cancellationToken);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Tenants with due work are found first, then jobs are claimed one at a time (one atomic <c>findOneAndUpdate</c> each, oldest next attempt
    /// first within a tenant), cycling over the tenants until <paramref name="limit"/> jobs are taken or nothing due remains. A claimed
    /// job is set to <c>Running</c> with the lease and its time of last change set to <paramref name="now"/>.
    /// </remarks>
    public async ValueTask<IReadOnlyList<MemoryGraphJob>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken cancellationToken = default)
    {
        var nowUtc = now.UtcDateTime;
        var filters = Builders<JobDocument>.Filter;
        var due = filters.Or(
            filters.And(filters.In(j => j.State, [nameof(MemoryGraphJobState.Pending), nameof(MemoryGraphJobState.Failed)]), filters.Lte(j => j.NextAttemptAt, nowUtc)),
            filters.And(filters.Eq(j => j.State, nameof(MemoryGraphJobState.Running)), filters.Lt(j => j.LeaseUntil, nowUtc)));

        // Round-robin over the tenants that have something due, so one tenant's backlog cannot starve another.
        var tenants = await _jobs.Distinct(j => j.TenantId, due).ToListAsync(cancellationToken);
        var claimed = new List<MemoryGraphJob>();
        var progressed = true;
        while (claimed.Count < limit && progressed && tenants.Count > 0)
        {
            progressed = false;
            foreach (var tenant in tenants.ToList())
            {
                if (claimed.Count >= limit)
                {
                    break;
                }

                var taken = await _jobs.FindOneAndUpdateAsync(
                    filters.And(due, filters.Eq(j => j.TenantId, tenant)),
                    Builders<JobDocument>.Update
                        .Set(j => j.State, nameof(MemoryGraphJobState.Running))
                        .Set(j => j.LeaseUntil, leaseUntil.UtcDateTime)
                        .Set(j => j.UpdatedAt, nowUtc),
                    new FindOneAndUpdateOptions<JobDocument>
                    {
                        Sort = Builders<JobDocument>.Sort.Ascending(j => j.NextAttemptAt),
                        ReturnDocument = ReturnDocument.After
                    },
                    cancellationToken);
                if (taken is null)
                {
                    tenants.Remove(tenant);
                }
                else
                {
                    claimed.Add(taken.ToJob());
                    progressed = true;
                }
            }
        }

        return claimed;
    }

    /// <inheritdoc />
    /// <remarks>Replaces the stored document by key with the lease cleared; nothing is inserted when the job does not exist.</remarks>
    public async ValueTask UpdateAsync(MemoryGraphJob job, CancellationToken cancellationToken = default)
    {
        var document = JobDocument.From(job with { LeaseUntil = null });
        await _jobs.ReplaceOneAsync(Builders<JobDocument>.Filter.Eq(j => j.Key, document.Key), document, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<MemoryGraphJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken = default)
        => (await _jobs.Find(j => j.Key == JobDocument.KeyOf(tenantId, jobId)).FirstOrDefaultAsync(cancellationToken))?.ToJob();

    /// <inheritdoc />
    /// <remarks>When several jobs exist for the memory, the most recently created one is returned.</remarks>
    public async ValueTask<MemoryGraphJob?> GetByMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
        => (await _jobs.Find(j => j.TenantId == tenantId && j.MemoryId == memoryId)
            .SortByDescending(j => j.CreatedAt).FirstOrDefaultAsync(cancellationToken))?.ToJob();

    /// <inheritdoc />
    /// <remarks>Most recently updated first, ties broken by document key; a negative <paramref name="offset"/> or <paramref name="limit"/> is treated as 0. A null or empty <paramref name="states"/> applies no state filter.</remarks>
    public async ValueTask<IReadOnlyList<MemoryGraphJob>> ListAsync(
        string tenantId, string? userId, IReadOnlyCollection<MemoryGraphJobState>? states, int limit, int offset,
        CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return [];
        }

        var filters = Builders<JobDocument>.Filter;
        var filter = filters.Eq(j => j.TenantId, tenantId);
        if (userId is not null)
        {
            filter &= filters.Eq(j => j.UserId, userId);
        }

        if (states is { Count: > 0 })
        {
            filter &= filters.In(j => j.State, states.Select(state => state.ToString()));
        }

        var documents = await _jobs.Find(filter)
            .SortByDescending(j => j.UpdatedAt).ThenBy(j => j.Key)
            .Skip(Math.Max(0, offset)).Limit(Math.Max(0, limit))
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.ToJob()).ToList();
    }

    /// <inheritdoc />
    /// <remarks>Computed by a MongoDB aggregation grouping on state, so a state without jobs is absent from the result.</remarks>
    public async ValueTask<MemoryGraphJobCounts> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        var filters = Builders<JobDocument>.Filter;
        var filter = filters.Eq(j => j.TenantId, tenantId);
        if (userId is not null)
        {
            filter &= filters.Eq(j => j.UserId, userId);
        }

        var groups = await _jobs.Aggregate().Match(filter)
            .Group(j => j.State, group => new { State = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return new MemoryGraphJobCounts(groups.ToDictionary(group => Enum.Parse<MemoryGraphJobState>(group.State), group => group.Count));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Considers jobs in <c>Failed</c>, <c>Dead</c>, <c>SkippedBudget</c> or <c>SkippedDisabled</c>, least recently updated first, and
    /// resets them to <c>Pending</c> with zero attempts, an error code and lease cleared and the next attempt set to <paramref name="now"/>.
    /// The keys are selected first and then updated with the state re-checked, so a job that changed in between is skipped.
    /// </remarks>
    public async ValueTask<int> RequeueAsync(
        string tenantId, string? userId, IReadOnlyCollection<string>? jobIds, int limit, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return 0;
        }

        var filters = Builders<JobDocument>.Filter;
        var filter = filters.Eq(j => j.TenantId, tenantId) & filters.In(j => j.State, Retryable);
        if (userId is not null)
        {
            filter &= filters.Eq(j => j.UserId, userId);
        }

        if (jobIds is not null)
        {
            filter &= filters.In(j => j.JobId, jobIds);
        }

        var keys = await _jobs.Find(filter).SortBy(j => j.UpdatedAt).Limit(Math.Max(0, limit)).Project(j => j.Key).ToListAsync(cancellationToken);
        if (keys.Count == 0)
        {
            return 0;
        }

        var result = await _jobs.UpdateManyAsync(
            filters.In(j => j.Key, keys) & filters.In(j => j.State, Retryable),
            Builders<JobDocument>.Update
                .Set(j => j.State, nameof(MemoryGraphJobState.Pending))
                .Set(j => j.Attempts, 0)
                .Set(j => j.NextAttemptAt, now.UtcDateTime)
                .Set(j => j.UpdatedAt, now.UtcDateTime)
                .Set(j => j.ErrorCode, (string?)null)
                .Set(j => j.LeaseUntil, (DateTime?)null),
            cancellationToken: cancellationToken);
        return (int)result.ModifiedCount;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteForMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
        => (int)(await _jobs.DeleteManyAsync(j => j.TenantId == tenantId && j.MemoryId == memoryId, cancellationToken)).DeletedCount;

    /// <inheritdoc />
    public async ValueTask<int> DeleteForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => (int)(await _jobs.DeleteManyAsync(j => j.TenantId == tenantId && j.UserId == userId, cancellationToken)).DeletedCount;

    /// <inheritdoc />
    /// <remarks>Not tenant-scoped: it applies to every tenant's jobs.</remarks>
    public async ValueTask<int> PurgeAsync(
        IReadOnlyCollection<MemoryGraphJobState> states, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        var names = states.Select(state => state.ToString()).ToList();
        var cutoff = olderThan.UtcDateTime;
        return (int)(await _jobs.DeleteManyAsync(j => names.Contains(j.State) && j.UpdatedAt < cutoff, cancellationToken)).DeletedCount;
    }

    /// <inheritdoc />
    /// <remarks>Not tenant-scoped; counts every pending job of the installation.</remarks>
    public async ValueTask<(int Pending, DateTimeOffset? OldestPending)> GetQueueStatsAsync(CancellationToken cancellationToken = default)
    {
        var pending = nameof(MemoryGraphJobState.Pending);
        var count = (int)await _jobs.CountDocumentsAsync(j => j.State == pending, cancellationToken: cancellationToken);
        if (count == 0)
        {
            return (0, null);
        }

        var oldest = await _jobs.Find(j => j.State == pending).SortBy(j => j.CreatedAt).Limit(1).Project(j => j.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        return (count, new DateTimeOffset(DateTime.SpecifyKind(oldest, DateTimeKind.Utc)));
    }

    /// <summary>The stored shape: flat fields, the state as its name and every instant as UTC.</summary>
    internal sealed class JobDocument
    {
        [BsonId]
        public string Key { get; set; } = string.Empty;

        public string JobId { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public string MemoryId { get; set; } = string.Empty;
        public string ContentHash { get; set; } = string.Empty;
        public string ExtractorVersion { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public int Attempts { get; set; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime NextAttemptAt { get; set; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime CreatedAt { get; set; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime UpdatedAt { get; set; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime? LeaseUntil { get; set; }

        public string? ErrorCode { get; set; }
        public string? AgentId { get; set; }
        public string? AgentName { get; set; }
        public string? SessionId { get; set; }
        public string? RunId { get; set; }
        public CountsDocument? Counts { get; set; }

        public static string KeyOf(string tenantId, string jobId) => $"{tenantId}\u001f{jobId}";

        public static JobDocument From(MemoryGraphJob job) => new()
        {
            Key = KeyOf(job.TenantId, job.Id),
            JobId = job.Id,
            TenantId = job.TenantId,
            UserId = job.UserId,
            MemoryId = job.MemoryId,
            ContentHash = job.ContentHash,
            ExtractorVersion = job.ExtractorVersion,
            State = job.State.ToString(),
            Attempts = job.Attempts,
            NextAttemptAt = job.NextAttemptAt.UtcDateTime,
            CreatedAt = job.CreatedAt.UtcDateTime,
            UpdatedAt = job.UpdatedAt.UtcDateTime,
            LeaseUntil = job.LeaseUntil?.UtcDateTime,
            ErrorCode = job.ErrorCode,
            AgentId = job.AgentId,
            AgentName = job.AgentName,
            SessionId = job.SessionId,
            RunId = job.RunId,
            Counts = job.Counts is null ? null : CountsDocument.From(job.Counts)
        };

        public MemoryGraphJob ToJob() => new(
            JobId, TenantId, UserId, MemoryId, ContentHash, ExtractorVersion, Enum.Parse<MemoryGraphJobState>(State), Attempts,
            Utc(NextAttemptAt), Utc(CreatedAt), Utc(UpdatedAt))
        {
            LeaseUntil = LeaseUntil is { } lease ? Utc(lease) : null,
            ErrorCode = ErrorCode,
            AgentId = AgentId,
            AgentName = AgentName,
            SessionId = SessionId,
            RunId = RunId,
            Counts = Counts?.ToStats()
        };

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    internal sealed class CountsDocument
    {
        public int ModelEntities { get; set; }
        public int ModelRelations { get; set; }
        public int DroppedUngrounded { get; set; }
        public int DroppedLowConfidence { get; set; }
        public int DroppedType { get; set; }
        public int DroppedHypothetical { get; set; }
        public int DroppedIncompatible { get; set; }
        public int DroppedUnverified { get; set; }
        public int StoredNegated { get; set; }
        public int Calls { get; set; }
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }

        public static CountsDocument From(ExtractionStats stats) => new()
        {
            ModelEntities = stats.ModelEntities,
            ModelRelations = stats.ModelRelations,
            DroppedUngrounded = stats.DroppedUngrounded,
            DroppedLowConfidence = stats.DroppedLowConfidence,
            DroppedType = stats.DroppedType,
            DroppedHypothetical = stats.DroppedHypothetical,
            DroppedIncompatible = stats.DroppedIncompatible,
            DroppedUnverified = stats.DroppedUnverified,
            StoredNegated = stats.StoredNegated,
            Calls = stats.Calls,
            InputTokens = stats.InputTokens,
            OutputTokens = stats.OutputTokens
        };

        public ExtractionStats ToStats() => new(
            ModelEntities, ModelRelations, DroppedUngrounded, DroppedLowConfidence, DroppedType, DroppedHypothetical,
            DroppedIncompatible, DroppedUnverified, StoredNegated, Calls, InputTokens, OutputTokens);
    }
}
