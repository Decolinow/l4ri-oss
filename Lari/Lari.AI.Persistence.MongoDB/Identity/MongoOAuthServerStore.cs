using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// MongoDB-backed <see cref="IOAuthServerStore"/> over <c>oauth_link_clients</c>, <c>oauth_link_grants</c> and
/// <c>oauth_link_user_markers</c>. Only hashes of secrets
/// and tokens are stored; a grant is changed only when its version still matches.
/// </summary>
public sealed class MongoOAuthServerStore : IOAuthServerStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<OAuthLinkClient> _clients;
    private readonly IMongoCollection<OAuthLinkGrant> _grants;
    private readonly IMongoCollection<UserMarker> _markers;

    /// <summary>Binds the store to its collections of <paramref name="database"/>.</summary>
    public MongoOAuthServerStore(IMongoDatabase database)
    {
        _clients = database.GetCollection<OAuthLinkClient>("oauth_link_clients");
        _grants = database.GetCollection<OAuthLinkGrant>("oauth_link_grants");
        _markers = database.GetCollection<UserMarker>("oauth_link_user_markers");
    }

    /// <summary>Creates the unique indexes, the lookup indexes and a TTL index that removes grants whose refresh token expired.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _clients.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<OAuthLinkClient>(
                    Builders<OAuthLinkClient>.IndexKeys.Ascending(value => value.TenantId), new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<OAuthLinkClient>(
                    Builders<OAuthLinkClient>.IndexKeys.Ascending(value => value.ClientId), new CreateIndexOptions { Unique = true })
            ],
            cancellationToken);
        var keys = Builders<OAuthLinkGrant>.IndexKeys;
        await _grants.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<OAuthLinkGrant>(keys.Ascending(value => value.AccessTokenHash), new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<OAuthLinkGrant>(keys.Ascending(value => value.RefreshTokenHash), new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<OAuthLinkGrant>(keys.Ascending(value => value.PreviousRefreshTokenHash)),
                new CreateIndexModel<OAuthLinkGrant>(keys.Ascending(value => value.CodeHash), new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<OAuthLinkGrant>(keys.Ascending(value => value.TenantId).Ascending(value => value.UserId)),
                new CreateIndexModel<OAuthLinkGrant>(
                    keys.Ascending(value => value.RefreshExpiresAt), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
            ],
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<OAuthLinkClient?> GetClientAsync(string clientId, CancellationToken cancellationToken = default)
        => await _clients.Find(value => value.ClientId == clientId).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<OAuthLinkClient?> GetClientByTenantAsync(string tenantId, CancellationToken cancellationToken = default)
        => await _clients.Find(value => value.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask SaveClientAsync(OAuthLinkClient client, CancellationToken cancellationToken = default)
        => await _clients.ReplaceOneAsync(
            value => value.TenantId == client.TenantId, client, new ReplaceOptions { IsUpsert = true }, cancellationToken);

    /// <inheritdoc />
    public async ValueTask AddGrantAsync(OAuthLinkGrant grant, CancellationToken cancellationToken = default)
        => await _grants.InsertOneAsync(grant, null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<OAuthLinkGrant?> GetGrantAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => await _grants.Find(value => value.Id == id && value.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<OAuthLinkGrant?> FindByAccessTokenAsync(string hash, CancellationToken cancellationToken = default)
        => await _grants.Find(value => value.AccessTokenHash == hash).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<OAuthLinkGrant?> FindByRefreshTokenAsync(string hash, CancellationToken cancellationToken = default)
        => await _grants.Find(value => value.RefreshTokenHash == hash || value.PreviousRefreshTokenHash == hash)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<OAuthLinkGrant?> FindByCodeAsync(string hash, CancellationToken cancellationToken = default)
        => await _grants.Find(value => value.CodeHash == hash).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OAuthLinkGrant>> ListGrantsAsync(
        string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<OAuthLinkGrant>.Filter.Eq(value => value.TenantId, tenantId);
        if (userId is not null)
        {
            filter &= Builders<OAuthLinkGrant>.Filter.Eq(value => value.UserId, userId);
        }

        return await _grants.Find(filter).SortByDescending(value => value.CreatedAt).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReplaceGrantAsync(
        OAuthLinkGrant grant, long expectedVersion, CancellationToken cancellationToken = default)
    {
        var result = await _grants.ReplaceOneAsync(
            value => value.Id == grant.Id && value.Version == expectedVersion, grant, cancellationToken: cancellationToken);
        return result.ModifiedCount > 0;
    }

    /// <inheritdoc />
    public async ValueTask SetUserMarkerAsync(
        string tenantId, string userId, string marker, CancellationToken cancellationToken = default)
    {
        var id = MarkerId(tenantId, userId);
        await _markers.ReplaceOneAsync(
            value => value.Id == id, new UserMarker(id, marker), new ReplaceOptions { IsUpsert = true }, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<string?> GetUserMarkerAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var id = MarkerId(tenantId, userId);
        return (await _markers.Find(value => value.Id == id).FirstOrDefaultAsync(cancellationToken))?.Marker;
    }

    private static string MarkerId(string tenantId, string userId) => $"{tenantId}\n{userId}";

    private sealed record UserMarker(string Id, string Marker);
}
