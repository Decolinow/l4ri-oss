using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelApprovals;

/// <summary>MongoDB-backed <see cref="IChannelSenderLinkStore"/> over <c>channel_sender_links</c>.</summary>
public sealed class MongoChannelSenderLinkStore(IMongoDatabase database) : IChannelSenderLinkStore, IChannelSenderLinkEraser, IMongoCollectionMigration
{
    private readonly IMongoCollection<ChannelSenderLink> _links = database.GetCollection<ChannelSenderLink>("channel_sender_links");

    /// <summary>Creates the index that allows one active link per sender; revoked links stay as history.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _links.Indexes.CreateOneAsync(
            new CreateIndexModel<ChannelSenderLink>(
                Builders<ChannelSenderLink>.IndexKeys
                    .Ascending(value => value.TenantId).Ascending(value => value.Channel)
                    .Ascending(value => value.ChannelAccountId).Ascending(value => value.SenderId),
                new CreateIndexOptions<ChannelSenderLink>
                {
                    Name = "ux_channel_sender_active",
                    Unique = true,
                    PartialFilterExpression = Builders<ChannelSenderLink>.Filter.Eq(value => value.Revoked, false)
                }),
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryAddAsync(ChannelSenderLink link, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        try
        {
            await _links.InsertOneAsync(link, null, cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask<ChannelSenderLink?> FindActiveAsync(
        string tenantId, string channel, string channelAccountId, string senderId, CancellationToken cancellationToken = default)
    {
        var link = await _links.Find(BySender(tenantId, channel, channelAccountId, senderId) & IsActive())
            .FirstOrDefaultAsync(cancellationToken);
        return link?.ValidUntil <= DateTimeOffset.UtcNow ? null : link;
    }

    /// <inheritdoc />
    public async ValueTask<ChannelSenderLink?> FindBySenderAsync(
        string tenantId, string channel, string channelAccountId, string senderId, CancellationToken cancellationToken = default)
        => await _links.Find(BySender(tenantId, channel, channelAccountId, senderId))
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChannelSenderLink>> ListActiveByChannelAsync(string channel, CancellationToken cancellationToken = default)
        => await _links.Find(Builders<ChannelSenderLink>.Filter.Where(link => link.Channel == channel && !link.Revoked) & IsActive())
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> TryUpdateAsync(ChannelSenderLink link, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        var filter = Builders<ChannelSenderLink>.Filter;
        // Documents written before the version existed have no field.
        var version = link.Version == 0
            ? filter.Eq(value => value.Version, 0) | filter.Exists(value => value.Version, false)
            : filter.Eq(value => value.Version, link.Version);
        var result = await _links.ReplaceOneAsync(
            filter.Where(value => value.Id == link.Id && value.TenantId == link.TenantId && !value.Revoked) & version,
            link with { Version = link.Version + 1 },
            cancellationToken: cancellationToken);
        return result.ModifiedCount == 1;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChannelSenderLink>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        => await _links.Find(link => link.TenantId == tenantId).SortBy(link => link.CreatedAt).ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<int> DeleteByUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => (int)(await _links.DeleteManyAsync(link => link.TenantId == tenantId && link.UserId == userId, cancellationToken)).DeletedCount;

    /// <inheritdoc />
    public async ValueTask<ChannelSenderLink?> RevokeAsync(
        string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default)
        => await _links.FindOneAndUpdateAsync<ChannelSenderLink>(
            link => link.Id == id && link.TenantId == tenantId && !link.Revoked,
            Builders<ChannelSenderLink>.Update
                .Set(link => link.Revoked, true)
                .Set(link => link.RevokedBy, revokedBy)
                .Set(link => link.RevokedAt, at)
                .Set(link => link.State, ChannelSenderLinkState.Revoked)
                .Set(link => link.CodeHash, null)
                .Inc(link => link.Version, 1),
            new FindOneAndUpdateOptions<ChannelSenderLink> { ReturnDocument = ReturnDocument.After },
            cancellationToken);

    private static FilterDefinition<ChannelSenderLink> BySender(string tenantId, string channel, string channelAccountId, string senderId)
        => Builders<ChannelSenderLink>.Filter.Where(link => link.TenantId == tenantId && link.Channel == channel
            && link.ChannelAccountId == channelAccountId && !link.Revoked
            && (link.SenderId == senderId || link.BusinessScopedUserId == senderId));

    // Not Eq(Active): documents written before the state existed have no field and are active.
    private static FilterDefinition<ChannelSenderLink> IsActive()
        => Builders<ChannelSenderLink>.Filter.Nin(
            link => link.State, [ChannelSenderLinkState.AwaitingConfirmation, ChannelSenderLinkState.Paused, ChannelSenderLinkState.Revoked]);
}
