using Lari.AI.Core.ChannelSettings;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelSettings;

/// <summary>MongoDB-backed <see cref="IChannelConversationStore"/> over <c>channel_conversations</c>.</summary>
public sealed class MongoChannelConversationStore(IMongoDatabase database) : IChannelConversationStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<ChannelConversationRecord> _conversations =
        database.GetCollection<ChannelConversationRecord>("channel_conversations");

    /// <summary>Creates the index that allows one conversation per tenant, channel, account and sender.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _conversations.Indexes.CreateOneAsync(
            new CreateIndexModel<ChannelConversationRecord>(
                Builders<ChannelConversationRecord>.IndexKeys
                    .Ascending(value => value.TenantId).Ascending(value => value.Channel)
                    .Ascending(value => value.ChannelAccountId).Ascending(value => value.ExternalConversationId),
                new CreateIndexOptions { Name = "ux_channel_conversation", Unique = true }),
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async ValueTask<ChannelConversationRecord?> GetAsync(
        string tenantId, string channel, string channelAccountId, string externalConversationId, CancellationToken cancellationToken = default)
        => await _conversations.Find(value => value.TenantId == tenantId && value.Channel == channel
                && value.ChannelAccountId == channelAccountId && value.ExternalConversationId == externalConversationId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryAddAsync(ChannelConversationRecord conversation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        try
        {
            await _conversations.InsertOneAsync(conversation, null, cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReplaceAsync(
        ChannelConversationRecord expected, ChannelConversationRecord next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(next);
        var result = await _conversations.ReplaceOneAsync(
            value => value.Id == expected.Id && value.AgentSessionId == expected.AgentSessionId
                && value.LastCustomerMessageAt == expected.LastCustomerMessageAt,
            next,
            cancellationToken: cancellationToken);
        return result.MatchedCount == 1;
    }
}
