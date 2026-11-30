using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Conversations;

/// <summary>
/// MongoDB-backed <see cref="IChatMessageStore"/> over <c>chat_messages</c>. Each message gets a per-session, strictly increasing
/// <c>Sequence</c> from a counter document in <c>chat_message_counters</c>, which orders messages that share a timestamp.
/// </summary>
public sealed class MongoChatStore : IChatMessageStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<ChatMessageRecord> _messages;
    private readonly IMongoCollection<ChatMessageCounter> _counters;

    /// <summary>Binds the store to the <c>chat_messages</c> and <c>chat_message_counters</c> collections of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoChatStore(IMongoDatabase database)
    {
        _messages = database.GetCollection<ChatMessageRecord>("chat_messages");
        _counters = database.GetCollection<ChatMessageCounter>(ChatMessageCounter.CollectionName);
    }

    /// <summary>One document per session holding the last sequence handed out to a message of that session.</summary>
    internal sealed class ChatMessageCounter
    {
        public const string CollectionName = "chat_message_counters";

        [BsonId]
        public Guid Id { get; set; }

        [BsonElement("next")]
        public long Next { get; set; }
    }

    /// <inheritdoc/>
    /// <remarks>Creates indexes on (session id, created descending) and (session id, created descending, sequence descending).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        // GetHistoryAsync sorts by CreatedAt desc
        // per session, but the index used to be SessionId-only — Mongo had to
        // sort every session's messages in memory. The compound
        // (SessionId, CreatedAt) index below covers both the equality filter and
        // the sort.
        var indexKeysDefinition = Builders<ChatMessageRecord>.IndexKeys
            .Ascending(m => m.SessionId)
            .Descending(m => m.CreatedAt);
        await _messages.Indexes.CreateOneAsync(
            new CreateIndexModel<ChatMessageRecord>(indexKeysDefinition),
            cancellationToken: cancellationToken);

        // Messages that share one timestamp are ordered by the per-session sequence.
        await _messages.Indexes.CreateOneAsync(
            new CreateIndexModel<ChatMessageRecord>(
                Builders<ChatMessageRecord>.IndexKeys
                    .Ascending(m => m.SessionId)
                    .Descending(m => m.CreatedAt)
                    .Descending(m => m.Sequence)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Atomically increments the session's counter (creating it on first use) and inserts the message with that value as its <c>Sequence</c>. The two steps are not transactional, so a failed insert leaves a gap in the sequence.</remarks>
    public async ValueTask AddAsync(ChatMessageRecord message, CancellationToken cancellationToken)
    {
        var counter = await _counters.FindOneAndUpdateAsync(
            Builders<ChatMessageCounter>.Filter.Eq(c => c.Id, message.SessionId),
            Builders<ChatMessageCounter>.Update.Inc(c => c.Next, 1L),
            new FindOneAndUpdateOptions<ChatMessageCounter> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            cancellationToken);
        await _messages.InsertOneAsync(message with { Sequence = counter.Next }, null, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns the newest <paramref name="limit"/> messages of the tenant's session in chronological order (oldest first); an empty list when <paramref name="limit"/> is not positive.</remarks>
    public async ValueTask<IReadOnlyList<ChatMessageRecord>> GetHistoryAsync(Guid sessionId, string tenantId, int limit = 50, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Array.Empty<ChatMessageRecord>();
        }

        var messages = await _messages.Find(m => m.SessionId == sessionId && m.TenantId == tenantId)
            .SortByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Sequence)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        messages.Reverse();
        return messages;
    }
}
