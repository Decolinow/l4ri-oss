using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Modules;

/// <summary>MongoDB-backed <see cref="IModuleConfigStore"/> over <c>module_config</c>: one document per (tenant, module, parameter). Names are matched exactly as stored (no normalization).</summary>
public sealed class MongoModuleConfigStore : IModuleConfigStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<ModuleConfigValue> _records;

    /// <summary>Binds the store to the <c>module_config</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoModuleConfigStore(IMongoDatabase database)
    {
        _records = database.GetCollection<ModuleConfigValue>("module_config");
    }

    /// <inheritdoc/>
    /// <remarks>Creates the unique index on (tenant, module name, parameter name).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _records.Indexes.CreateOneAsync(
            new CreateIndexModel<ModuleConfigValue>(
                Builders<ModuleConfigValue>.IndexKeys
                    .Ascending(value => value.TenantId)
                    .Ascending(value => value.ModuleName)
                    .Ascending(value => value.ParameterName),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<ModuleConfigValue?> GetAsync(
        string tenantId,
        string moduleName,
        string parameterName,
        CancellationToken cancellationToken = default)
    {
        return await _records
            .Find(value => value.TenantId == tenantId
                        && value.ModuleName == moduleName
                        && value.ParameterName == parameterName)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        var matches = await _records
            .Find(value => value.TenantId == tenantId && value.ModuleName == moduleName)
            .ToListAsync(cancellationToken);
        return matches;
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the value of the (tenant, module, parameter) key, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        ModuleConfigValue value,
        CancellationToken cancellationToken = default)
    {
        await _records.ReplaceOneAsync(
            record => record.TenantId == value.TenantId
                   && record.ModuleName == value.ModuleName
                   && record.ParameterName == value.ParameterName,
            value,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }
}
