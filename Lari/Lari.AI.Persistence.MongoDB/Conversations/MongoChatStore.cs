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
    /// <remarks>
    /// The message id is the document <c>_id</c>, so it is a unique key: a message that is already there is read back, and an insert that loses a
    /// race against another replica is turned into "already there". The counter is only incremented when the message is not found, so a repeated
    /// call leaves no gap; a lost race leaves one.
    /// </remarks>
    public async ValueTask<ChatMessageAddResult> AddIfAbsentAsync(ChatMessageRecord message, CancellationToken cancellationToken = default)
    {
        var existing = await FindAsync(message, cancellationToken);
        if (existing is not null)
        {
            return new ChatMessageAddResult(existing, false);
        }

        var counter = await _counters.FindOneAndUpdateAsync(
            Builders<ChatMessageCounter>.Filter.Eq(c => c.Id, message.SessionId),
            Builders<ChatMessageCounter>.Update.Inc(c => c.Next, 1L),
            new FindOneAndUpdateOptions<ChatMessageCounter> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            cancellationToken);
        var stored = message with { Sequence = counter.Next };
        try
        {
            await _messages.InsertOneAsync(stored, null, cancellationToken);
            return new ChatMessageAddResult(stored, true);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var winner = await FindAsync(message, cancellationToken);
            return new ChatMessageAddResult(winner ?? stored, false);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<int> DeleteMessagesAsync(
        Guid sessionId, string tenantId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default)
    {
        var filter = Builders<ChatMessageRecord>.Filter;
        var result = await _messages.DeleteManyAsync(
            filter.Eq(m => m.SessionId, sessionId) & filter.Eq(m => m.TenantId, tenantId) & filter.In(m => m.Id, messageIds),
            cancellationToken);
        return (int)Math.Min(result.DeletedCount, int.MaxValue);
    }

    private Task<ChatMessageRecord?> FindAsync(ChatMessageRecord message, CancellationToken cancellationToken)
        => _messages.Find(m => m.Id == message.Id && m.SessionId == message.SessionId && m.TenantId == message.TenantId)
            .FirstOrDefaultAsync(cancellationToken)!;

    /// <inheritdoc/>
    /// <remarks>Reads by the session's sequence (the (session, created, sequence) index covers the session filter); an empty list when <paramref name="limit"/> is not positive.</remarks>
    public async ValueTask<IReadOnlyList<ChatMessageRecord>> GetAfterAsync(
        Guid sessionId,
        string tenantId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Array.Empty<ChatMessageRecord>();
        }

        return await _messages.Find(m => m.SessionId == sessionId && m.TenantId == tenantId && m.Sequence > afterSequence)
            .SortBy(m => m.Sequence)
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<ChatMessageRecord>> GetBeforeAsync(
        Guid sessionId,
        string tenantId,
        long beforeSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Array.Empty<ChatMessageRecord>();
        }

        var messages = await _messages.Find(m => m.SessionId == sessionId && m.TenantId == tenantId && m.Sequence < beforeSequence)
            .SortByDescending(m => m.Sequence)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        messages.Reverse();
        return messages;
    }

    /// <inheritdoc/>
    /// <remarks>Finds the message by id, then reads by its sequence; <see langword="null"/> when no message of the tenant's session has that id.</remarks>
    public async ValueTask<IReadOnlyList<ChatMessageRecord>?> GetAfterMessageAsync(
        Guid sessionId,
        string tenantId,
        Guid afterMessageId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var anchor = await _messages.Find(m => m.Id == afterMessageId && m.SessionId == sessionId && m.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);
        return anchor is null ? null : await GetAfterAsync(sessionId, tenantId, anchor.Sequence, limit, cancellationToken);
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
