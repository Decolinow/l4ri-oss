using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Agents;

/// <summary>
/// Durable <see cref="ICliApprovalStore"/>. Every transition is one conditional <c>findOneAndUpdate</c>, so concurrent
/// workers cannot both consume an approval, and a unique <c>LiveKey</c> (present only while a record is pending or
/// approved) keeps a request from ever creating a second live record for the same operation.
/// </summary>
public sealed class MongoCliApprovalStore : ICliApprovalStore, IMongoCollectionMigration
{
    /// <summary>How long a finished or expired record stays readable before Mongo removes it.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private readonly IMongoCollection<ApprovalDocument> _records;
    private readonly TimeProvider _clock;

    /// <summary>Binds the store to the <c>cli_approvals</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="clock">Time source used for expiry; defaults to <see cref="TimeProvider.System"/>.</param>
    public MongoCliApprovalStore(IMongoDatabase database, TimeProvider? clock = null)
    {
        _records = database.GetCollection<ApprovalDocument>("cli_approvals");
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    /// <remarks>Creates the partial unique index <c>ux_live_key</c> (only where <c>LiveKey</c> exists), the <c>ix_tenant_created</c> listing index, and the TTL index <c>ttl_purge</c> that removes a record at its <c>PurgeAt</c> time.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<ApprovalDocument>.IndexKeys;
        await _records.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<ApprovalDocument>(keys.Ascending(d => d.LiveKey), new CreateIndexOptions<ApprovalDocument>
            {
                Name = "ux_live_key",
                Unique = true,
                PartialFilterExpression = Builders<ApprovalDocument>.Filter.Exists(d => d.LiveKey)
            }),
            new CreateIndexModel<ApprovalDocument>(keys.Ascending(d => d.TenantId).Descending(d => d.CreatedAt), new CreateIndexOptions { Name = "ix_tenant_created" }),
            new CreateIndexModel<ApprovalDocument>(keys.Ascending(d => d.PurgeAt), new CreateIndexOptions { Name = "ttl_purge", ExpireAfter = TimeSpan.Zero })
        ], cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns the existing live (pending or approved) record for the operation when there is one, otherwise inserts a pending record. Retries up to three times on duplicate-key races and throws <see cref="InvalidOperationException"/> when it still cannot create or find the record.</remarks>
    public async ValueTask<CliApprovalRecord> RequestAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, string summary,
        TimeSpan timeToLive, CancellationToken cancellationToken, Guid? runId = null)
    {
        var liveKey = LiveKeyOf(tenantId, userId, sessionKey, operation, argumentsHash);
        var now = _clock.GetUtcNow().UtcDateTime;
        var build = Builders<ApprovalDocument>.Filter;

        // A record that expired while still pending/approved would block the unique key: retire it first.
        await _records.UpdateManyAsync(
            build.Eq(d => d.LiveKey, liveKey) & build.Lte(d => d.ExpiresAt, now),
            Builders<ApprovalDocument>.Update.Set(d => d.State, nameof(CliApprovalState.Expired)).Unset(d => d.LiveKey),
            cancellationToken: cancellationToken);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await _records.Find(build.Eq(d => d.LiveKey, liveKey)).FirstOrDefaultAsync(cancellationToken);
            if (existing is not null) return existing.ToRecord(_clock.GetUtcNow());

            var created = new ApprovalDocument
            {
                Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, SessionKey = sessionKey, Operation = operation,
                ArgumentsHash = argumentsHash, Summary = summary, State = nameof(CliApprovalState.Pending),
                CreatedAt = now, ExpiresAt = now + timeToLive, PurgeAt = now + timeToLive + Retention, LiveKey = liveKey, RunId = runId
            };
            try
            {
                await _records.InsertOneAsync(created, cancellationToken: cancellationToken);
                return created.ToRecord(_clock.GetUtcNow());
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another worker created the live record first: read it on the next pass.
            }
        }
        throw new InvalidOperationException("Could not create or find the live approval after repeated conflicts.");
    }

    /// <inheritdoc/>
    /// <remarks>Atomically moves an approved, unexpired record to consumed and releases its live key, so only one caller can succeed.</remarks>
    public async ValueTask<bool> TryConsumeAsync(
        string tenantId, string userId, string sessionKey, string operation, string argumentsHash, CancellationToken cancellationToken)
    {
        var build = Builders<ApprovalDocument>.Filter;
        var consumed = await _records.FindOneAndUpdateAsync(
            build.Eq(d => d.LiveKey, LiveKeyOf(tenantId, userId, sessionKey, operation, argumentsHash))
                & build.Eq(d => d.State, nameof(CliApprovalState.Approved)) & build.Gt(d => d.ExpiresAt, _clock.GetUtcNow().UtcDateTime),
            Builders<ApprovalDocument>.Update.Set(d => d.State, nameof(CliApprovalState.Consumed)).Unset(d => d.LiveKey),
            cancellationToken: cancellationToken);
        return consumed is not null;
    }

    /// <inheritdoc/>
    /// <remarks>Only a pending, unexpired record of the tenant can be decided; an approval keeps the live key, a rejection releases it. Returns <see langword="null"/> otherwise.</remarks>
    public async ValueTask<CliApprovalRecord?> DecideAsync(Guid id, string tenantId, bool approve, string decidedBy, CancellationToken cancellationToken)
    {
        var build = Builders<ApprovalDocument>.Filter;
        var update = Builders<ApprovalDocument>.Update
            .Set(d => d.State, approve ? nameof(CliApprovalState.Approved) : nameof(CliApprovalState.Rejected))
            .Set(d => d.DecidedBy, decidedBy);
        if (!approve) update = update.Unset(d => d.LiveKey);

        var decided = await _records.FindOneAndUpdateAsync(
            build.Eq(d => d.Id, id) & build.Eq(d => d.TenantId, tenantId) & build.Eq(d => d.State, nameof(CliApprovalState.Pending))
                & build.Gt(d => d.ExpiresAt, _clock.GetUtcNow().UtcDateTime),
            update, new FindOneAndUpdateOptions<ApprovalDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
        return decided?.ToRecord(_clock.GetUtcNow());
    }

    /// <inheritdoc/>
    /// <remarks>Only a pending or approved, unexpired record of the tenant can be revoked; the live key is released. Returns <see langword="null"/> otherwise.</remarks>
    public async ValueTask<CliApprovalRecord?> RevokeAsync(Guid id, string tenantId, string revokedBy, CancellationToken cancellationToken)
    {
        var build = Builders<ApprovalDocument>.Filter;
        var revoked = await _records.FindOneAndUpdateAsync(
            build.Eq(d => d.Id, id) & build.Eq(d => d.TenantId, tenantId)
                & build.In(d => d.State, [nameof(CliApprovalState.Pending), nameof(CliApprovalState.Approved)])
                & build.Gt(d => d.ExpiresAt, _clock.GetUtcNow().UtcDateTime),
            Builders<ApprovalDocument>.Update.Set(d => d.State, nameof(CliApprovalState.Revoked)).Set(d => d.DecidedBy, revokedBy).Unset(d => d.LiveKey),
            new FindOneAndUpdateOptions<ApprovalDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
        return revoked?.ToRecord(_clock.GetUtcNow());
    }

    /// <inheritdoc/>
    public async ValueTask<CliApprovalRecord?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
    {
        var build = Builders<ApprovalDocument>.Filter;
        var document = await _records.Find(build.Eq(d => d.Id, id) & build.Eq(d => d.TenantId, tenantId)).FirstOrDefaultAsync(cancellationToken);
        return document?.ToRecord(_clock.GetUtcNow());
    }

    /// <inheritdoc/>
    /// <remarks>Newest first, capped at 1000 records; a pending or approved record past its expiry is reported as expired.</remarks>
    public async ValueTask<IReadOnlyList<CliApprovalRecord>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken)
    {
        var build = Builders<ApprovalDocument>.Filter;
        var filter = build.Eq(d => d.TenantId, tenantId);
        if (userId is not null) filter &= build.Eq(d => d.UserId, userId);

        var documents = await _records.Find(filter).SortByDescending(d => d.CreatedAt).Limit(1000).ToListAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        return documents.Select(d => d.ToRecord(now)).ToArray();
    }

    // One field identifies the live record of an operation; tenant, user and session are part of it so isolation holds.
    private static string LiveKeyOf(string tenant, string user, string session, string operation, string hash) =>
        string.Join('\u001f', tenant, user, session, operation, hash);

    internal sealed class ApprovalDocument
    {
        [BsonId] public Guid Id { get; set; }
        public string TenantId { get; set; } = "";
        public string UserId { get; set; } = "";
        public string SessionKey { get; set; } = "";
        public string Operation { get; set; } = "";
        public string ArgumentsHash { get; set; } = "";
        public string Summary { get; set; } = "";
        public string State { get; set; } = nameof(CliApprovalState.Pending);
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime CreatedAt { get; set; }
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime ExpiresAt { get; set; }
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime PurgeAt { get; set; }
        public string? DecidedBy { get; set; }
        [BsonIgnoreIfNull] public Guid? RunId { get; set; }
        [BsonIgnoreIfNull] public string? LiveKey { get; set; }

        public CliApprovalRecord ToRecord(DateTimeOffset now)
        {
            var state = Enum.Parse<CliApprovalState>(State);
            var expires = new DateTimeOffset(DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Utc));
            if (state is CliApprovalState.Pending or CliApprovalState.Approved && now >= expires) state = CliApprovalState.Expired;
            return new CliApprovalRecord(Id, TenantId, UserId, SessionKey, Operation, ArgumentsHash, Summary, state,
                new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)), expires, DecidedBy, RunId);
        }
    }
}
