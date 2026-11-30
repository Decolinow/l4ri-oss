using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Modules;

/// <summary>PostgreSQL <see cref="IModuleEnablementStore"/> in <c>lari_module_enablement</c>: one JSONB record per <c>(tenant_id, module_name)</c>, stored as given without normalization.</summary>
public sealed class PostgresModuleEnablementStore : PostgresStoreBase, IModuleEnablementStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_module_enablement (
            tenant_id TEXT NOT NULL,
            module_name TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, module_name)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_module_enablement</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresModuleEnablementStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>A module without a stored record gets <see cref="ModuleEnablementRecord.CreateDefault"/>; the default is not persisted.</remarks>
    public async ValueTask<ModuleEnablementRecord> GetAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_module_enablement WHERE tenant_id = $1 AND module_name = $2",
            connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = moduleName } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return ModuleEnablementRecord.CreateDefault(tenantId, moduleName);
        }

        return Deserialize<ModuleEnablementRecord>(reader.GetString(0));
    }

    /// <inheritdoc />
    /// <remarks>Only records that were stored are listed, in no specified order.</remarks>
    public async ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_module_enablement WHERE tenant_id = $1",
            connection)
        {
            Parameters = { new() { Value = tenantId } }
        };

        var results = new List<ModuleEnablementRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<ModuleEnablementRecord>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, module_name)</c>.</remarks>
    public async ValueTask UpsertAsync(
        ModuleEnablementRecord record,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_module_enablement (tenant_id, module_name, data)
            VALUES ($1, $2, $3)
            ON CONFLICT (tenant_id, module_name)
            DO UPDATE SET data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = record.TenantId },
                new() { Value = record.ModuleName },
                JsonbParameter(Serialize(record))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
