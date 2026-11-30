using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Modules;

/// <summary>
/// MongoDB-backed <see cref="IModuleEnablementStore"/> over <c>module_enablement</c>: one record per tenant and module. Module names are
/// matched case-insensitively (English collation, secondary strength) and written lower-cased and trimmed.
/// </summary>
public sealed class MongoModuleEnablementStore : IModuleEnablementStore, IMongoCollectionMigration
{
    private static readonly Collation ModuleNameCollation = new(
        locale: "en",
        strength: CollationStrength.Secondary);

    private readonly IMongoCollection<ModuleEnablementRecord> _records;

    /// <summary>Binds the store to the <c>module_enablement</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoModuleEnablementStore(IMongoDatabase database)
    {
        _records = database.GetCollection<ModuleEnablementRecord>("module_enablement");
    }

    /// <summary>Name of the case-insensitive index that serves <see cref="GetAsync"/> and <see cref="UpsertAsync"/>.</summary>
    internal const string CollatedIndexName = "ix_module_enablement_tenant_module_ci";

    /// <summary>
    /// The indexes of the collection. The unique index (default collation) guarantees one record per tenant and module and serves
    /// <see cref="ListAsync"/>. <see cref="GetAsync"/> and <see cref="UpsertAsync"/> compare the module name under
    /// <see cref="ModuleNameCollation"/>, and MongoDB uses an index for a string comparison only when the index has the same
    /// collation: without the second index every read is a collection scan. It is not unique, so rows written before the module name
    /// was lower-cased cannot make the index build fail.
    /// </summary>
    internal static IReadOnlyList<CreateIndexModel<ModuleEnablementRecord>> IndexModels { get; } =
    [
        new CreateIndexModel<ModuleEnablementRecord>(
            Builders<ModuleEnablementRecord>.IndexKeys
                .Ascending(value => value.TenantId)
                .Ascending(value => value.ModuleName),
            new CreateIndexOptions { Unique = true }),
        new CreateIndexModel<ModuleEnablementRecord>(
            Builders<ModuleEnablementRecord>.IndexKeys
                .Ascending(value => value.TenantId)
                .Ascending(value => value.ModuleName),
            new CreateIndexOptions { Name = CollatedIndexName, Collation = ModuleNameCollation }),
    ];

    /// <inheritdoc/>
    /// <remarks>Creates the unique (tenant, module) index and the non-unique case-insensitive <c>ix_module_enablement_tenant_module_ci</c> index that serves the collated lookups.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        foreach (var index in IndexModels)
        {
            await _records.Indexes.CreateOneAsync(index, cancellationToken: cancellationToken);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Returns <c>ModuleEnablementRecord.CreateDefault</c> (not persisted) when no record exists. The module name is trimmed and compared case-insensitively.</remarks>
    public async ValueTask<ModuleEnablementRecord> GetAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<ModuleEnablementRecord>.Filter.Eq(
                value => value.TenantId, tenantId)
            & Builders<ModuleEnablementRecord>.Filter.Eq(
                value => value.ModuleName, moduleName.Trim());
        return await _records
            .Find(filter, new FindOptions
            {
                Collation = ModuleNameCollation
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? ModuleEnablementRecord.CreateDefault(tenantId, moduleName);
    }

    /// <inheritdoc/>
    /// <remarks>All records of the tenant, in no defined order.</remarks>
    public async ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var matches = await _records
            .Find(value => value.TenantId == tenantId)
            .ToListAsync(cancellationToken);
        return matches;
    }

    /// <inheritdoc/>
    /// <remarks>Stores the record with the module name trimmed and lower-cased, replacing the one that matches the tenant and module name case-insensitively and inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        ModuleEnablementRecord record,
        CancellationToken cancellationToken = default)
    {
        var normalizedRecord = record with
        {
            ModuleName = record.ModuleName.Trim().ToLowerInvariant()
        };
        var filter = Builders<ModuleEnablementRecord>.Filter.Eq(
                value => value.TenantId, normalizedRecord.TenantId)
            & Builders<ModuleEnablementRecord>.Filter.Eq(
                value => value.ModuleName, normalizedRecord.ModuleName);
        await _records.ReplaceOneAsync(
            filter,
            normalizedRecord,
            new ReplaceOptions
            {
                IsUpsert = true,
                Collation = ModuleNameCollation
            },
            cancellationToken);
    }
}
