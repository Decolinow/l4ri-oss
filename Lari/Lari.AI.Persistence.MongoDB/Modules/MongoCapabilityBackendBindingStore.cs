using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Modules;

/// <summary>
/// MongoDB-backed <see cref="ICapabilityBackendBindingStore"/>.
/// One document per (tenant, category, capability); the unique index makes the
/// binding idempotent across hosts sharing the same MongoDB.
/// </summary>
public sealed class MongoCapabilityBackendBindingStore : ICapabilityBackendBindingStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<CapabilityBackendBinding> _records;

    /// <summary>Binds the store to the <c>capability_backend_bindings</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoCapabilityBackendBindingStore(IMongoDatabase database)
    {
        _records = database.GetCollection<CapabilityBackendBinding>("capability_backend_bindings");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant, category, capability).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<CapabilityBackendBinding>(
                Builders<CapabilityBackendBinding>.IndexKeys
                    .Ascending(value => value.TenantId)
                    .Ascending(value => value.Category)
                    .Ascending(value => value.Capability),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns the bound module name, or <see langword="null"/> when no binding exists.</remarks>
    public async ValueTask<string?> GetAsync(
        string tenantId,
        ModuleCategory category,
        string capability,
        CancellationToken cancellationToken = default)
    {
        var binding = await _records
            .Find(record => record.TenantId == tenantId
                         && record.Category == category
                         && record.Capability == capability)
            .FirstOrDefaultAsync(cancellationToken);
        return binding?.ModuleName;
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the binding of (tenant, category, capability) with a default-stamped one, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        string tenantId,
        ModuleCategory category,
        string capability,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        var binding = CapabilityBackendBinding.CreateDefault(
            tenantId, category, capability, moduleName);
        await _records.ReplaceOneAsync(
            record => record.TenantId == tenantId
                   && record.Category == category
                   && record.Capability == capability,
            binding,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Sorted by category, then capability.</remarks>
    public async ValueTask<IReadOnlyList<CapabilityBackendBinding>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var bindings = await _records
            .Find(record => record.TenantId == tenantId)
            .SortBy(record => record.Category)
            .ThenBy(record => record.Capability)
            .ToListAsync(cancellationToken);
        return bindings;
    }
}
