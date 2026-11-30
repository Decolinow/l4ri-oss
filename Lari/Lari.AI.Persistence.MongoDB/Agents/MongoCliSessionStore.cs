using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Agents;

/// <summary>
/// Durable <see cref="ICliSessionStore"/>. The lease is taken with one conditional update, and a stale record is replaced
/// only when it is still unlocked, so two workers cannot both resume the same external session.
/// </summary>
public sealed class MongoCliSessionStore : ICliSessionStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<SessionDocument> _records;
    private readonly TimeProvider _clock;

    /// <summary>Binds the store to the <c>cli_sessions</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="clock">Time source used for expiry and leases; defaults to <see cref="TimeProvider.System"/>.</param>
    public MongoCliSessionStore(IMongoDatabase database, TimeProvider? clock = null)
    {
        _records = database.GetCollection<SessionDocument>("cli_sessions");
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index <c>ux_tenant_session</c> on (tenant, session key) and the <c>ix_expires</c> index on the expiry time.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<SessionDocument>.IndexKeys;
        await _records.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<SessionDocument>(keys.Ascending(d => d.TenantId).Ascending(d => d.SessionKey),
                new CreateIndexOptions { Name = "ux_tenant_session", Unique = true }),
            new CreateIndexModel<SessionDocument>(keys.Ascending(d => d.ExpiresAt), new CreateIndexOptions { Name = "ix_expires" })
        ], cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Up to five attempts: resume an unlocked, unexpired record of the same route and cursor; otherwise report a held lease as non-persistent; otherwise replace the stale record. When contention persists it returns a non-persistent lease, which is always safe.</remarks>
    public async ValueTask<CliSessionLease> AcquireAsync(
        string tenantId, string sessionKey, string profileId, string profileRevision, string connectionId, string connectionRevision,
        string model, int cursor, TimeSpan timeToLive, TimeSpan leaseFor, CancellationToken cancellationToken)
    {
        var build = Builders<SessionDocument>.Filter;
        var identity = build.Eq(d => d.TenantId, tenantId) & build.Eq(d => d.SessionKey, sessionKey);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var unlocked = build.Or(build.Eq(d => d.LockedUntil, null), build.Lte(d => d.LockedUntil, now));

            // 1. Resume: only an unlocked, unexpired record of the same route whose cursor matches the transcript.
            var resumed = await _records.FindOneAndUpdateAsync(
                identity & unlocked
                    & build.Eq(d => d.ProfileId, profileId) & build.Eq(d => d.ProfileRevision, profileRevision)
                    & build.Eq(d => d.ConnectionId, connectionId) & build.Eq(d => d.ConnectionRevision, connectionRevision)
                    & build.Eq(d => d.Model, model) & build.Gt(d => d.ExpiresAt, now)
                    & build.Ne(d => d.ExternalId, null) & build.Eq(d => d.Cursor, cursor),
                Builders<SessionDocument>.Update.Set(d => d.LockedUntil, now + leaseFor),
                new FindOneAndUpdateOptions<SessionDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
            if (resumed is not null) return new CliSessionLease(resumed.ToRecord(), true, true, []);

            var existing = await _records.Find(identity).FirstOrDefaultAsync(cancellationToken);

            // 2. A held lease means a concurrent attempt: this one runs from the transcript and persists nothing.
            if (existing is not null && existing.LockedUntil is { } until && until > now)
                return new CliSessionLease(existing.ToRecord(), false, false, []);

            // 3. Replace the stale record (or create the first one) with a fresh record this attempt owns.
            var created = new SessionDocument
            {
                Id = Guid.NewGuid(), TenantId = tenantId, SessionKey = sessionKey, ProfileId = profileId, ProfileRevision = profileRevision,
                ConnectionId = connectionId, ConnectionRevision = connectionRevision, Model = model, ExternalId = null,
                Cursor = cursor, ExpiresAt = now + timeToLive, LockedUntil = now + leaseFor
            };
            if (existing is not null)
            {
                // The new record has a new id (its private directory is keyed by it), so the stale one is removed first,
                // and only if it is still the same unlocked record; otherwise someone else changed it and we look again.
                var deleted = await _records.DeleteOneAsync(identity & build.Eq(d => d.Id, existing.Id) & unlocked, cancellationToken);
                if (deleted.DeletedCount == 0) continue;
            }
            try
            {
                await _records.InsertOneAsync(created, cancellationToken: cancellationToken);
                return new CliSessionLease(created.ToRecord(), false, true, existing is null ? [] : [existing.Id]);
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // A concurrent attempt inserted first: look again (it now holds the lease, so this one runs unpersisted).
            }
        }

        // Persistently contended: run without persistence, which is always safe.
        var last = await _records.Find(identity).FirstOrDefaultAsync(cancellationToken);
        var fallback = last?.ToRecord() ?? new CliSessionRecord(Guid.NewGuid(), tenantId, sessionKey, profileId, profileRevision,
            connectionId, connectionRevision, model, null, cursor, _clock.GetUtcNow() + timeToLive, _clock.GetUtcNow() + leaseFor);
        return new CliSessionLease(fallback, false, false, []);
    }

    /// <inheritdoc/>
    /// <remarks>Stores the external id and cursor, extends the expiry and releases the lease.</remarks>
    public async ValueTask CommitAsync(Guid id, string externalId, int cursor, TimeSpan timeToLive, CancellationToken cancellationToken) =>
        await _records.UpdateOneAsync(
            Builders<SessionDocument>.Filter.Eq(d => d.Id, id),
            Builders<SessionDocument>.Update.Set(d => d.ExternalId, externalId).Set(d => d.Cursor, cursor)
                .Set(d => d.ExpiresAt, _clock.GetUtcNow().UtcDateTime + timeToLive).Set(d => d.LockedUntil, null),
            cancellationToken: cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Deletes the record by id regardless of its lease and always returns the id.</remarks>
    public async ValueTask<IReadOnlyList<Guid>> DiscardAsync(Guid id, CancellationToken cancellationToken)
    {
        await _records.DeleteOneAsync(Builders<SessionDocument>.Filter.Eq(d => d.Id, id), cancellationToken);
        return [id];
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<Guid>> DeleteSessionAsync(string tenantId, string sessionKey, CancellationToken cancellationToken)
    {
        var build = Builders<SessionDocument>.Filter;
        var removed = await _records.FindOneAndDeleteAsync(build.Eq(d => d.TenantId, tenantId) & build.Eq(d => d.SessionKey, sessionKey),
            cancellationToken: cancellationToken);
        return removed is null ? [] : [removed.Id];
    }

    /// <inheritdoc/>
    /// <remarks>Removes expired records whose lease is not held, one at a time (at most 1000 per call), and returns their ids.</remarks>
    public async ValueTask<IReadOnlyList<Guid>> RemoveExpiredAsync(CancellationToken cancellationToken)
    {
        var build = Builders<SessionDocument>.Filter;
        var ids = new List<Guid>();
        // One document at a time keeps each removal atomic with its own expiry and lease check.
        for (var i = 0; i < 1000; i++)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var removed = await _records.FindOneAndDeleteAsync(
                build.Lte(d => d.ExpiresAt, now) & build.Or(build.Eq(d => d.LockedUntil, null), build.Lte(d => d.LockedUntil, now)),
                cancellationToken: cancellationToken);
            if (removed is null) break;
            ids.Add(removed.Id);
        }
        return ids;
    }

    internal sealed class SessionDocument
    {
        [BsonId] public Guid Id { get; set; }
        public string TenantId { get; set; } = "";
        public string SessionKey { get; set; } = "";
        public string ProfileId { get; set; } = "";
        public string ProfileRevision { get; set; } = "";
        public string ConnectionId { get; set; } = "";
        public string ConnectionRevision { get; set; } = "";
        public string Model { get; set; } = "";
        public string? ExternalId { get; set; }
        public int Cursor { get; set; }
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime ExpiresAt { get; set; }
        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime? LockedUntil { get; set; }

        public CliSessionRecord ToRecord() => new(Id, TenantId, SessionKey, ProfileId, ProfileRevision, ConnectionId, ConnectionRevision,
            Model, ExternalId, Cursor, new DateTimeOffset(DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Utc)),
            LockedUntil is { } locked ? new DateTimeOffset(DateTime.SpecifyKind(locked, DateTimeKind.Utc)) : null);
    }
}
