using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Conversations;

/// <summary>
/// Durable <see cref="ILargeInputQuotaStore"/> in the <c>chat_input_usage</c> collection: one counter document per session
/// (<c>{ _id: { t, u, s }, files, bytes }</c>) and one per user (<c>{ _id: { t, u }, bytes }</c>, the sum of the user's sessions). The bundled
/// MongoDB is a single node without a replica set, so there are no multi-document transactions: a reservation is two conditional
/// <c>FindOneAndUpdate</c> operations, each with its cap in the filter so that the check and the increment are one atomic step, the session
/// first and then the user. When the user cap refuses, the session increment is given back. Two replicas therefore cannot both pass a cap;
/// the only window is the instant between the two steps, in which a session shows a reservation that is about to be given back, which can
/// only make a competing reservation of the same session fail early, never pass a cap.
/// </summary>
public sealed class MongoLargeInputQuotaStore : ILargeInputQuotaStore, IMongoCollectionMigration
{
    private const string CollectionName = "chat_input_usage";
    private const int MaxAttempts = 6;

    private readonly IMongoCollection<BsonDocument> _counters;

    /// <summary>Binds the store to the <c>chat_input_usage</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is <see langword="null"/>.</exception>
    public MongoLargeInputQuotaStore(IMongoDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _counters = database.GetCollection<BsonDocument>(CollectionName);
    }

    /// <inheritdoc/>
    /// <remarks>Does nothing: the collection is addressed by <c>_id</c> only and needs no extra index.</remarks>
    // The collection is addressed by _id only; it needs no index of its own.
    public Task MigrateAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static BsonDocument UserKey(string tenantId, string userId) => new() { { "t", tenantId }, { "u", userId } };

    private static BsonDocument SessionKey(string tenantId, string userId, string sessionId) => new() { { "t", tenantId }, { "u", userId }, { "s", sessionId } };

    private static FilterDefinition<BsonDocument> ById(BsonDocument id) => Builders<BsonDocument>.Filter.Eq("_id", id);

    /// <inheritdoc/>
    /// <remarks>Two conditional increments with the caps in the filter (session files and bytes, then the user's bytes); when the user cap refuses, the session increment is given back. Retries up to six times while counter documents are being created or changed concurrently, then throws <see cref="TimeoutException"/>.</remarks>
    public async ValueTask<LargeInputQuotaResult> TryReserveAsync(
        string tenantId, string userId, string sessionId, long bytes, LargeInputQuotaLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var sessionKey = SessionKey(tenantId, userId, sessionId);
        var userKey = UserKey(tenantId, userId);
        var filters = Builders<BsonDocument>.Filter;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // 1. The session's own caps: a file more, and bytes more.
            var sessionFits = filters.And(
                ById(sessionKey),
                filters.Lt("files", limits.MaxFilesPerSession),
                filters.Lte("bytes", limits.MaxBytesPerSession - bytes));
            var reserved = await _counters.FindOneAndUpdateAsync(
                sessionFits,
                Builders<BsonDocument>.Update.Inc("files", 1).Inc("bytes", bytes),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reserved is null)
            {
                var session = await _counters.Find(ById(sessionKey)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (session is null)
                {
                    await EnsureAsync(sessionKey, withFiles: true, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var files = session.GetValue("files", 0).ToInt64();
                var current = session.GetValue("bytes", 0).ToInt64();
                if (files >= limits.MaxFilesPerSession)
                    return LargeInputQuotaResult.Refused(LargeInputQuotaKeys.FilesPerSession, limits.MaxFilesPerSession, files);
                if (current + bytes > limits.MaxBytesPerSession)
                    return LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerSession, limits.MaxBytesPerSession, current);
                continue; // The session changed between the two reads: decide again.
            }

            // 2. The user's total across sessions.
            var userFits = filters.And(ById(userKey), filters.Lte("bytes", limits.MaxBytesPerUser - bytes));
            var userReserved = await _counters.FindOneAndUpdateAsync(
                userFits, Builders<BsonDocument>.Update.Inc("bytes", bytes), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (userReserved is not null) return LargeInputQuotaResult.Allowed;

            // Refused (or the user document does not exist yet): give the session's reservation back before anything else.
            await _counters.UpdateOneAsync(
                ById(sessionKey), Builders<BsonDocument>.Update.Inc("files", -1).Inc("bytes", -bytes), cancellationToken: CancellationToken.None).ConfigureAwait(false);
            var user = await _counters.Find(ById(userKey)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (user is null)
            {
                await EnsureAsync(userKey, withFiles: false, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var used = user.GetValue("bytes", 0).ToInt64();
            if (used + bytes > limits.MaxBytesPerUser)
                return LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerUser, limits.MaxBytesPerUser, used);
        }

        throw new TimeoutException("The chat input quota could not be reserved: the counters stayed contended.");
    }

    /// <inheritdoc/>
    /// <remarks>Subtracts one file and <paramref name="bytes"/> from the session counter and the bytes from the user counter; neither counter goes below zero, and releasing against a missing counter does nothing.</remarks>
    public async ValueTask ReleaseAsync(string tenantId, string userId, string sessionId, long bytes, CancellationToken cancellationToken = default)
    {
        await _counters.UpdateOneAsync(
            ById(SessionKey(tenantId, userId, sessionId)),
            Subtract(files: 1, bytes),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await _counters.UpdateOneAsync(ById(UserKey(tenantId, userId)), Subtract(files: 0, bytes), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Overwrites the session counter with the given values (negative values are clamped to 0) and applies the byte difference to the user counter, creating either document when needed.</remarks>
    public async ValueTask SetSessionUsageAsync(
        string tenantId, string userId, string sessionId, int files, long bytes, CancellationToken cancellationToken = default)
    {
        var before = await _counters.FindOneAndUpdateAsync(
            ById(SessionKey(tenantId, userId, sessionId)),
            Builders<BsonDocument>.Update.Set("files", Math.Max(0, files)).Set("bytes", Math.Max(0L, bytes)),
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.Before },
            cancellationToken).ConfigureAwait(false);
        var delta = Math.Max(0L, bytes) - (before?.GetValue("bytes", 0).ToInt64() ?? 0L);
        if (delta != 0) await AddToUserAsync(tenantId, userId, delta, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Removes the session counter and subtracts its bytes from the user counter (never below zero).</remarks>
    public async ValueTask DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
    {
        var removed = await _counters.FindOneAndDeleteAsync(ById(SessionKey(tenantId, userId, sessionId)), cancellationToken: cancellationToken).ConfigureAwait(false);
        var bytes = removed?.GetValue("bytes", 0).ToInt64() ?? 0L;
        if (bytes > 0) await AddToUserAsync(tenantId, userId, -bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a zero counter document when none exists; another replica creating it first is not an error.</summary>
    private async Task EnsureAsync(BsonDocument key, bool withFiles, CancellationToken cancellationToken)
    {
        var update = Builders<BsonDocument>.Update.SetOnInsert("bytes", 0L);
        if (withFiles) update = update.SetOnInsert("files", 0);
        try
        {
            await _counters.UpdateOneAsync(ById(key), update, new UpdateOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Created by another replica between the check and the upsert.
        }
    }

    private async Task AddToUserAsync(string tenantId, string userId, long delta, CancellationToken cancellationToken)
    {
        var update = Builders<BsonDocument>.Update.Pipeline(PipelineDefinition<BsonDocument, BsonDocument>.Create(
        [
            new BsonDocument("$set", new BsonDocument("bytes", new BsonDocument("$max", new BsonArray
            {
                0L,
                new BsonDocument("$add", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$bytes", 0L }), delta }),
            }))),
        ]));
        try
        {
            await _counters.UpdateOneAsync(ById(UserKey(tenantId, userId)), update, new UpdateOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            await _counters.UpdateOneAsync(ById(UserKey(tenantId, userId)), update, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>An update that takes a file and bytes off a counter without going below zero (the counters are only ever a hint of the files).</summary>
    private static UpdateDefinition<BsonDocument> Subtract(int files, long bytes)
    {
        var set = new BsonDocument
        {
            { "bytes", new BsonDocument("$max", new BsonArray { 0L, new BsonDocument("$subtract", new BsonArray { "$bytes", bytes }) }) },
        };
        if (files > 0)
            set.Add("files", new BsonDocument("$max", new BsonArray { 0, new BsonDocument("$subtract", new BsonArray { "$files", files }) }));
        return Builders<BsonDocument>.Update.Pipeline(PipelineDefinition<BsonDocument, BsonDocument>.Create([new BsonDocument("$set", set)]));
    }
}
