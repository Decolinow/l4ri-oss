using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Rag;

/// <summary>
/// MongoDB-backed <see cref="IRagPolicyStore"/> (collection <c>rag_policies</c>).
/// Tenant ids are normalized with <c>Trim().ToLowerInvariant()</c> in the
/// document key, so the same policy id under two tenants stays two independent
/// documents.
/// </summary>
public sealed class MongoRagPolicyStore : IRagPolicyStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<RagPolicyDocument> _policies;

    /// <summary>Binds the <c>rag_policies</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the RAG policy collection.</param>
    public MongoRagPolicyStore(IMongoDatabase database)
    {
        _policies = database.GetCollection<RagPolicyDocument>("rag_policies");
    }

    /// <summary>Creates the non-unique <c>tenant_name</c> index on <c>(TenantKey, Name)</c> of <c>rag_policies</c>.</summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _policies.Indexes.CreateOneAsync(
            new CreateIndexModel<RagPolicyDocument>(
                Builders<RagPolicyDocument>.IndexKeys
                    .Ascending(document => document.TenantKey)
                    .Ascending(document => document.Name),
                new CreateIndexOptions { Name = "tenant_name" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<RagPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = BuildKey(NormalizeTenant(tenantId), id);
        var document = await _policies
            .Find(value => value.Id == key)
            .FirstOrDefaultAsync(cancellationToken);
        return document?.Policy;
    }

    /// <inheritdoc />
    /// <remarks>Policies are returned sorted by name.</remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<IReadOnlyList<RagPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var tenantKey = NormalizeTenant(tenantId);
        var documents = await _policies
            .Find(value => value.TenantKey == tenantKey)
            .SortBy(value => value.Name)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.Policy).ToArray();
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The policy tenant id or name is null, empty or whitespace.</exception>
    public async ValueTask UpsertAsync(
        RagPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Name);
        var tenantKey = NormalizeTenant(policy.TenantId);
        var key = BuildKey(tenantKey, policy.Id);
        await _policies.ReplaceOneAsync(
            value => value.Id == key,
            new RagPolicyDocument
            {
                Id = key,
                TenantKey = tenantKey,
                Name = policy.Name,
                Policy = policy
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = BuildKey(NormalizeTenant(tenantId), id);
        var result = await _policies.DeleteOneAsync(value => value.Id == key, cancellationToken);
        return result.DeletedCount > 0;
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static string BuildKey(string tenantKey, Guid id) => $"{tenantKey}|{id:N}";
}

internal sealed class RagPolicyDocument
{
    [BsonId]
    public required string Id { get; init; }

    public required string TenantKey { get; init; }

    public required string Name { get; init; }

    public required RagPolicy Policy { get; init; }
}
