using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// MongoDB-backed <see cref="IPersonalAccessTokenStore"/> over the <c>personal_access_tokens</c> collection. Only the hash of a token value
/// is stored. The hash is unique, so a value can resolve to one token only; every read by id or list filters by tenant.
/// </summary>
public sealed class MongoPersonalAccessTokenStore : IPersonalAccessTokenStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<PersonalAccessToken> _tokens;

    /// <summary>Binds the store to the <c>personal_access_tokens</c> collection of <paramref name="database"/>.</summary>
    public MongoPersonalAccessTokenStore(IMongoDatabase database)
    {
        _tokens = database.GetCollection<PersonalAccessToken>("personal_access_tokens");
    }

    /// <summary>Creates the unique index on the hash and the listing index on (tenant, user).</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _tokens.Indexes.CreateOneAsync(
            new CreateIndexModel<PersonalAccessToken>(
                Builders<PersonalAccessToken>.IndexKeys.Ascending(value => value.SecretHash),
                new CreateIndexOptions { Name = "secret_hash", Unique = true }),
            cancellationToken: cancellationToken);
        await _tokens.Indexes.CreateOneAsync(
            new CreateIndexModel<PersonalAccessToken>(
                Builders<PersonalAccessToken>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.UserId),
                new CreateIndexOptions { Name = "tenant_user" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask CreateAsync(PersonalAccessToken token, CancellationToken cancellationToken = default)
        => await _tokens.InsertOneAsync(token with { TenantId = Normalize(token.TenantId) }, null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<PersonalAccessToken?> GetByHashAsync(string secretHash, CancellationToken cancellationToken = default)
        => await _tokens.Find(value => value.SecretHash == secretHash).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<PersonalAccessToken?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        return await _tokens.Find(value => value.Id == id && value.TenantId == tenant).FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<PersonalAccessToken>> ListAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        var filter = Builders<PersonalAccessToken>.Filter.Eq(value => value.TenantId, tenant);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            filter &= Builders<PersonalAccessToken>.Filter.Eq(value => value.UserId, userId);
        }

        return await _tokens.Find(filter).SortByDescending(value => value.CreatedAt).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> RevokeAsync(string tenantId, Guid id, string revokedBy, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        var result = await _tokens.UpdateOneAsync(
            value => value.Id == id && value.TenantId == tenant && value.RevokedAt == null,
            Builders<PersonalAccessToken>.Update.Set(value => value.RevokedAt, at).Set(value => value.RevokedBy, revokedBy),
            cancellationToken: cancellationToken);
        return result.ModifiedCount > 0;
    }

    /// <inheritdoc />
    public async ValueTask TouchAsync(string tenantId, Guid id, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        await _tokens.UpdateOneAsync(
            value => value.Id == id && value.TenantId == tenant,
            Builders<PersonalAccessToken>.Update.Set(value => value.LastUsedAt, at),
            cancellationToken: cancellationToken);
    }

    private static string Normalize(string tenantId) => (tenantId ?? string.Empty).Trim().ToLowerInvariant();
}
