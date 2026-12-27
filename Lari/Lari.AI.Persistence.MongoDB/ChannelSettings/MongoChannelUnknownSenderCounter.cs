using Lari.AI.Core.ChannelSettings;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelSettings;

/// <summary>MongoDB-backed <see cref="IChannelUnknownSenderCounter"/> over <c>channel_unknown_senders</c>.</summary>
public sealed class MongoChannelUnknownSenderCounter(IMongoDatabase database) : IChannelUnknownSenderCounter, IMongoCollectionMigration
{
    private readonly IMongoCollection<Document> _counts = database.GetCollection<Document>("channel_unknown_senders");

    /// <summary>Nothing to create: the id is the only key.</summary>
    public Task MigrateAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async ValueTask AddAsync(string tenantId, string channel, long messages, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var key = Key(tenantId, channel);
        await _counts.UpdateOneAsync(
            value => value.Id == key,
            Builders<Document>.Update
                .Inc(value => value.Messages, messages)
                .Max(value => value.LastAtTicks, at.UtcTicks),
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelUnknownSenders> GetAsync(string tenantId, string channel, CancellationToken cancellationToken = default)
    {
        var key = Key(tenantId, channel);
        return await _counts.Find(value => value.Id == key).FirstOrDefaultAsync(cancellationToken) is { } found
            ? new ChannelUnknownSenders(found.Messages, new DateTimeOffset(found.LastAtTicks, TimeSpan.Zero))
            : new ChannelUnknownSenders(0, null);
    }

    // A channel name has no '|', so two pairs never share a key.
    private static string Key(string tenantId, string channel) => $"{channel}|{tenantId}";

    private sealed class Document
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public long Messages { get; set; }

        public long LastAtTicks { get; set; }
    }
}
