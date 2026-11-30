using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Secrets;

/// <summary>MongoDB-backed <see cref="ISecretStore"/> over <c>secrets</c>: one <see cref="SecretRecord"/> per (tenant, key); the record is stored as given (this store neither encrypts nor transforms the value) and every query is scoped by tenant.</summary>
public sealed class MongoSecretStore : ISecretStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<SecretRecord> _secrets;

    /// <summary>Binds the store to the <c>secrets</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoSecretStore(IMongoDatabase database)
    {
        _secrets = database.GetCollection<SecretRecord>("secrets");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant id, key).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        // Ensure index for fast retrieval and tenant isolation
        await _secrets.Indexes.CreateOneAsync(
            new CreateIndexModel<SecretRecord>(
                Builders<SecretRecord>.IndexKeys.Ascending(s => s.TenantId).Ascending(s => s.Key),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        return await _secrets.Find(s => s.TenantId == tenantId && s.Key == key)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        return await _secrets.Find(s => s.TenantId == tenantId)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the record of the (tenant, key) pair, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default)
    {
        await _secrets.ReplaceOneAsync(
            s => s.TenantId == secret.TenantId && s.Key == secret.Key,
            secret,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        var result = await _secrets.DeleteOneAsync(
            s => s.TenantId == tenantId && s.Key == key,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}
