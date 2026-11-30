using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// Durable host-global embedding pricing overrides. Configuration seeds are
/// inserted only when their deterministic id is absent, so an administrator's
/// edits remain authoritative across host restarts.
/// </summary>
public sealed class MongoEmbeddingPricingOverrideStore : IEmbeddingPricingOverrideStore, IMongoCollectionMigration
{
    private static readonly Collation ProviderModelCollation = new(
        "en",
        strength: CollationStrength.Secondary);

    private readonly IMongoCollection<EmbeddingPricingOverride> _overrides;
    private readonly IReadOnlyList<EmbeddingPricingOverride> _initialOverrides;

    /// <summary>Binds the store to the <c>embedding_pricing_overrides</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="initialOverrides">Configuration seeds inserted by <see cref="MigrateAsync"/> only when their id is not stored yet; none when <see langword="null"/>.</param>
    public MongoEmbeddingPricingOverrideStore(
        IMongoDatabase database,
        IEnumerable<EmbeddingPricingOverride>? initialOverrides = null)
    {
        _overrides = database.GetCollection<EmbeddingPricingOverride>("embedding_pricing_overrides");
        _initialOverrides = (initialOverrides ?? []).ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique (provider, model name) index with a case-insensitive collation (English, secondary strength), then inserts each configured seed with a set-on-insert upsert keyed by its id, so existing administrator edits are never overwritten.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _overrides.Indexes.CreateOneAsync(
            new CreateIndexModel<EmbeddingPricingOverride>(
                Builders<EmbeddingPricingOverride>.IndexKeys
                    .Ascending(pricing => pricing.Provider)
                    .Ascending(pricing => pricing.ModelName),
                new CreateIndexOptions
                {
                    Unique = true,
                    Collation = ProviderModelCollation
                }),
            cancellationToken: cancellationToken);

        foreach (var pricingOverride in _initialOverrides)
        {
            var seedOnInsert = Builders<EmbeddingPricingOverride>.Update
                .SetOnInsert(pricing => pricing.Provider, pricingOverride.Provider)
                .SetOnInsert(pricing => pricing.ModelName, pricingOverride.ModelName)
                .SetOnInsert(pricing => pricing.PricePer1M, pricingOverride.PricePer1M)
                .SetOnInsert(pricing => pricing.Currency, pricingOverride.Currency)
                .SetOnInsert(pricing => pricing.UpdatedAt, pricingOverride.UpdatedAt)
                .SetOnInsert(pricing => pricing.UpdatedBy, pricingOverride.UpdatedBy);

            await _overrides.UpdateOneAsync(
                pricing => pricing.Id == pricingOverride.Id,
                seedOnInsert,
                new UpdateOptions { IsUpsert = true },
                cancellationToken);
        }
    }

    /// <inheritdoc/>
    public async Task<EmbeddingPricingOverride?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
        => await _overrides.Find(pricing => pricing.Id == id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Sorted by provider then model name with the same case-insensitive collation as the unique index.</remarks>
    public async Task<IReadOnlyList<EmbeddingPricingOverride>> ListAsync(
        CancellationToken cancellationToken = default)
        // The sort uses the same case-insensitive collation as the unique index, so "bravo" lists before "Zulu" like the other stores.
        => await _overrides.Find(Builders<EmbeddingPricingOverride>.Filter.Empty, new FindOptions { Collation = ProviderModelCollation })
            .SortBy(pricing => pricing.Provider)
            .ThenBy(pricing => pricing.ModelName)
            .ToListAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Replaces the document with the same id, inserting it when absent.</remarks>
    public Task UpsertAsync(
        EmbeddingPricingOverride pricingOverride,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pricingOverride);

        return _overrides.ReplaceOneAsync(
            current => current.Id == pricingOverride.Id,
            pricingOverride,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = await _overrides.DeleteOneAsync(
            pricing => pricing.Id == id,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}
