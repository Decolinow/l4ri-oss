using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.UserMedia;

/// <summary>
/// MongoDB-backed <see cref="IUserMediaRecordStore"/>: the records in the <c>user_media</c> collection (one document per media id,
/// the id is the document <c>_id</c>) and the sweeper lease in <c>user_media_leases</c> (one document per lease name). Every
/// owner-scoped read and write filters on tenant and owner together with the id, so another user's record is simply not found.
/// Dates are stored as UTC BSON dates (millisecond precision) and the state as text.
/// </summary>
public sealed class MongoUserMediaRecordStore : IUserMediaRecordStore, IMongoCollectionMigration
{
    private const int DuplicateKeyCode = 11000;
    private static readonly TimeSpan QuotaLeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QuotaLeaseWait = TimeSpan.FromSeconds(15);

    // Uploads of one owner in this process queue here (first come, first served) instead of all polling the lease, which under
    // load let a caller lose every round until its wait ran out. The lease still serialises the other processes.
    private static readonly SemaphoreSlim[] OwnerGates = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    private readonly IMongoCollection<UserMediaDocument> _records;
    private readonly IMongoCollection<UserMediaLeaseDocument> _leases;

    /// <summary>Binds the store to the <c>user_media</c> and <c>user_media_leases</c> collections of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoUserMediaRecordStore(IMongoDatabase database)
    {
        _records = database.GetCollection<UserMediaDocument>("user_media");
        _leases = database.GetCollection<UserMediaLeaseDocument>("user_media_leases");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the indexes <c>owner_created</c> (tenant, owner, newest first), <c>owner_correlation</c> (tenant, owner, correlation id) and <c>state_expires</c> (state, expiry, id) that serve the owner list and the sweeper.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<UserMediaDocument>.IndexKeys;
        await _records.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<UserMediaDocument>(
                    keys.Ascending(d => d.TenantId).Ascending(d => d.OwnerUserId).Descending(d => d.CreatedAtUtc),
                    new CreateIndexOptions { Name = "owner_created" }),
                new CreateIndexModel<UserMediaDocument>(
                    keys.Ascending(d => d.TenantId).Ascending(d => d.OwnerUserId).Ascending(d => d.CorrelationId),
                    new CreateIndexOptions { Name = "owner_correlation" }),
                new CreateIndexModel<UserMediaDocument>(
                    keys.Ascending(d => d.State).Ascending(d => d.ExpiresAtUtc).Ascending(d => d.Id),
                    new CreateIndexOptions { Name = "state_expires" }),
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask InsertAsync(UserMediaRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _records.InsertOneAsync(UserMediaDocument.From(record), cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// MongoDB has no cross-document lock on a standalone server, so the uploads of one owner take the lease <c>quota:{tenant}:{owner}</c>
    /// (the same conditional upsert the sweeper uses, timed with the real clock, 30 seconds so a crashed holder frees it) around the
    /// count and the insert. A caller that cannot get the lease within 15 seconds gets a <see cref="TimeoutException"/> and stores nothing.
    /// </remarks>
    public async ValueTask<UserMediaQuotaInsert> InsertWithinQuotaAsync(
        UserMediaRecord record, int maxItems, long maxBytes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var name = "quota:" + record.TenantId + "\u001f" + record.OwnerUserId;
        var gate = OwnerGates[(uint)StringComparer.Ordinal.GetHashCode(name) % OwnerGates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var holder = Guid.NewGuid().ToString("N");
            var deadline = DateTimeOffset.UtcNow + QuotaLeaseWait;
            while (!await TryAcquireLeaseAsync(name, holder, DateTimeOffset.UtcNow, QuotaLeaseDuration, cancellationToken))
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException("The media quota of the owner is busy; try again.");
                }

                await Task.Delay(Random.Shared.Next(10, 40), cancellationToken);
            }

            try
            {
                var usage = await GetUsageAsync(record.TenantId, record.OwnerUserId, now, cancellationToken);
                var exceeded = UserMediaQuotaInsert.Check(usage, record.SizeBytes, maxItems, maxBytes);
                if (exceeded is null)
                {
                    await InsertAsync(record, cancellationToken);
                }

                return UserMediaQuotaInsert.From(usage, exceeded);
            }
            finally
            {
                await ReleaseLeaseAsync(name, holder, CancellationToken.None);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask<UserMediaRecord?> GetAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        var document = await _records.Find(OwnedBy(tenantId, ownerUserId, mediaId)).FirstOrDefaultAsync(cancellationToken);
        return document?.ToRecord();
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReplaceAsync(UserMediaRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var result = await _records.ReplaceOneAsync(
            OwnedBy(record.TenantId, record.OwnerUserId, record.MediaId), UserMediaDocument.From(record), cancellationToken: cancellationToken);
        return result.MatchedCount > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReplaceIfStateAsync(UserMediaRecord record, UserMediaState expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var filter = OwnedBy(record.TenantId, record.OwnerUserId, record.MediaId)
            & Builders<UserMediaDocument>.Filter.Eq(d => d.State, expected.ToString());
        var result = await _records.ReplaceOneAsync(filter, UserMediaDocument.From(record), cancellationToken: cancellationToken);
        return result.MatchedCount > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RemoveAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        var result = await _records.DeleteOneAsync(OwnedBy(tenantId, ownerUserId, mediaId), cancellationToken);
        return result.DeletedCount > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListByOwnerAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default)
    {
        var documents = await _records
            .Find(d => d.TenantId == tenantId && d.OwnerUserId == ownerUserId)
            .SortByDescending(d => d.CreatedAtUtc)
            .ThenBy(d => d.Id)
            .ToListAsync(cancellationToken);
        return documents.Select(d => d.ToRecord()).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(
        string tenantId, string ownerUserId, string correlationId, CancellationToken cancellationToken = default)
    {
        var documents = await _records
            .Find(d => d.TenantId == tenantId && d.OwnerUserId == ownerUserId && d.CorrelationId == correlationId)
            .SortByDescending(d => d.CreatedAtUtc)
            .ThenBy(d => d.Id)
            .ToListAsync(cancellationToken);
        return documents.Select(d => d.ToRecord()).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask<UserMediaUsage> GetUsageAsync(string tenantId, string ownerUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var nowUtc = now.UtcDateTime;
        var sizes = await _records
            .Find(d => d.TenantId == tenantId && d.OwnerUserId == ownerUserId && d.State == nameof(UserMediaState.Available) && d.ExpiresAtUtc > nowUtc)
            .Project(d => d.SizeBytes)
            .ToListAsync(cancellationToken);
        return new UserMediaUsage(sizes.Count, sizes.Sum());
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListDueAsync(DateTimeOffset now, int limit, UserMediaDueCursor? after = null, CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return [];
        }

        var builder = Builders<UserMediaDocument>.Filter;
        var nowUtc = now.UtcDateTime;
        var filter = builder.Eq(d => d.State, nameof(UserMediaState.Available)) & builder.Lte(d => d.ExpiresAtUtc, nowUtc);
        if (after is not null)
        {
            var afterUtc = after.ExpiresAt.UtcDateTime;
            filter &= builder.Gt(d => d.ExpiresAtUtc, afterUtc)
                | (builder.Eq(d => d.ExpiresAtUtc, afterUtc) & builder.Gt(d => d.Id, after.MediaId));
        }

        var documents = await _records.Find(filter)
            .SortBy(d => d.ExpiresAtUtc).ThenBy(d => d.Id)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return documents.Select(d => d.ToRecord()).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListTombstonesAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        // The driver reads a limit of 0 as no limit at all.
        if (limit <= 0)
        {
            return [];
        }

        var olderUtc = olderThan.UtcDateTime;
        var documents = await _records
            .Find(d => d.State != nameof(UserMediaState.Available) && d.ExpiresAtUtc <= olderUtc)
            .SortBy(d => d.ExpiresAtUtc)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return documents.Select(d => d.ToRecord()).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>A conditional upsert: it matches the lease when it is expired or already held by <paramref name="holder"/>; when another holder has it the upsert collides with the existing <c>_id</c> and the duplicate-key error means "not acquired".</remarks>
    public async ValueTask<bool> TryAcquireLeaseAsync(string name, string holder, DateTimeOffset now, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var builder = Builders<UserMediaLeaseDocument>.Filter;
        var filter = builder.Eq(d => d.Id, name) & (builder.Lte(d => d.UntilUtc, now.UtcDateTime) | builder.Eq(d => d.Holder, holder));
        var update = Builders<UserMediaLeaseDocument>.Update
            .Set(d => d.Holder, holder)
            .Set(d => d.UntilUtc, (now + duration).UtcDateTime);
        try
        {
            await _leases.FindOneAndUpdateAsync(
                filter, update, new FindOneAndUpdateOptions<UserMediaLeaseDocument> { IsUpsert = true }, cancellationToken);
            return true;
        }
        catch (MongoCommandException exception) when (exception.Code == DuplicateKeyCode)
        {
            return false;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async ValueTask ReleaseLeaseAsync(string name, string holder, CancellationToken cancellationToken = default)
        => await _leases.DeleteOneAsync(d => d.Id == name && d.Holder == holder, cancellationToken);

    private static FilterDefinition<UserMediaDocument> OwnedBy(string tenantId, string ownerUserId, string mediaId)
        => Builders<UserMediaDocument>.Filter.Where(d => d.Id == mediaId && d.TenantId == tenantId && d.OwnerUserId == ownerUserId);
}

internal sealed class UserMediaDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TenantId { get; init; }

    public required string OwnerUserId { get; init; }

    public required string StorageKey { get; init; }

    public required string ContentType { get; init; }

    public required long SizeBytes { get; init; }

    public required string Sha256 { get; init; }

    public required string Source { get; init; }

    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public required DateTime CreatedAtUtc { get; init; }

    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public required DateTime ExpiresAtUtc { get; init; }

    public required string State { get; init; }

    public string? SessionId { get; init; }

    public string? CorrelationId { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public static UserMediaDocument From(UserMediaRecord record) => new()
    {
        Id = record.MediaId,
        TenantId = record.TenantId,
        OwnerUserId = record.OwnerUserId,
        StorageKey = record.StorageKey,
        ContentType = record.ContentType,
        SizeBytes = record.SizeBytes,
        Sha256 = record.Sha256,
        Source = record.Source,
        CreatedAtUtc = record.CreatedAt.UtcDateTime,
        ExpiresAtUtc = record.ExpiresAt.UtcDateTime,
        State = record.State.ToString(),
        SessionId = record.SessionId,
        CorrelationId = record.CorrelationId,
        Width = record.Width,
        Height = record.Height,
    };

    public UserMediaRecord ToRecord() => new(
        Id, TenantId, OwnerUserId, StorageKey, ContentType, SizeBytes, Sha256, Source,
        new DateTimeOffset(DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc)),
        new DateTimeOffset(DateTime.SpecifyKind(ExpiresAtUtc, DateTimeKind.Utc)),
        Enum.Parse<UserMediaState>(State), SessionId, CorrelationId, Width, Height);
}

internal sealed class UserMediaLeaseDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string Holder { get; init; }

    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public required DateTime UntilUtc { get; init; }
}
