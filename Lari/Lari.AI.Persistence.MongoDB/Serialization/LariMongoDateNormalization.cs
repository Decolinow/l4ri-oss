using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Serialization;

/// <summary>
/// One-off maintenance for documents that an earlier version stored with a non-UTC <see cref="DateTimeOffset"/> (see
/// <see cref="UtcDateTimeOffsetSerializer"/>). Such documents are read correctly without it; running it makes exact comparisons
/// (a time bound, a keyset-cursor tie) exact for them too.
/// </summary>
public static class LariMongoDateNormalization
{
    private const long TicksPerMinute = TimeSpan.TicksPerMinute;

    /// <summary>
    /// Rewrites each given <see cref="DateTimeOffset"/> field (a dotted path such as <c>Timestamp</c> or <c>Agent.CreatedAt</c>) that has a non-zero
    /// <c>Offset</c> to its UTC reading: <c>Ticks</c> shifted to UTC and <c>Offset</c> 0. The instant and the leading <c>DateTime</c> do not change,
    /// the update is idempotent, and documents already in UTC are not touched.
    /// </summary>
    /// <returns>The number of field updates applied (a document counts once per field).</returns>
    public static async Task<long> NormalizeAsync(
        IMongoDatabase database,
        string collectionName,
        IEnumerable<string> fieldPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentNullException.ThrowIfNull(fieldPaths);

        var collection = database.GetCollection<BsonDocument>(collectionName);
        long updated = 0;
        foreach (var field in fieldPaths)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(field);
            var needsWork = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Exists(field + ".Ticks"),
                Builders<BsonDocument>.Filter.Ne(field + ".Offset", 0));

            // Offset is in minutes; Ticks is the local clock reading, so UTC ticks = Ticks - Offset * TicksPerMinute.
            var shift = new BsonDocument("$set", new BsonDocument
            {
                { field + ".Ticks", new BsonDocument("$subtract", new BsonArray
                    {
                        "$" + field + ".Ticks",
                        new BsonDocument("$multiply", new BsonArray { "$" + field + ".Offset", TicksPerMinute })
                    }) },
                { field + ".Offset", 0 }
            });

            var result = await collection.UpdateManyAsync(
                needsWork,
                Builders<BsonDocument>.Update.Pipeline(new[] { shift }),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            updated += result.ModifiedCount;
        }

        return updated;
    }
}
