using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Modules;

/// <summary>PostgreSQL <see cref="IModuleConfigStore"/> in <c>lari_module_config</c>: one JSONB value per <c>(tenant_id, module_name, parameter_name)</c>, stored as given without normalization.</summary>
public sealed class PostgresModuleConfigStore : PostgresStoreBase, IModuleConfigStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_module_config (
            tenant_id TEXT NOT NULL,
            module_name TEXT NOT NULL,
            parameter_name TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, module_name, parameter_name)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_module_config</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresModuleConfigStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public async ValueTask<ModuleConfigValue?> GetAsync(
        string tenantId,
        string moduleName,
        string parameterName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_module_config
            WHERE tenant_id = $1 AND module_name = $2 AND parameter_name = $3
            """,
            connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = moduleName }, new() { Value = parameterName } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return Deserialize<ModuleConfigValue>(reader.GetString(0));
    }

    /// <inheritdoc />
    /// <remarks>The order of the returned values is not specified (no <c>ORDER BY</c>).</remarks>
    public async ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_module_config WHERE tenant_id = $1 AND module_name = $2",
            connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = moduleName } }
        };

        var results = new List<ModuleConfigValue>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<ModuleConfigValue>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, module_name, parameter_name)</c>.</remarks>
    public async ValueTask UpsertAsync(
        ModuleConfigValue value,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_module_config (tenant_id, module_name, parameter_name, data)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (tenant_id, module_name, parameter_name)
            DO UPDATE SET data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = value.TenantId },
                new() { Value = value.ModuleName },
                new() { Value = value.ParameterName },
                JsonbParameter(Serialize(value))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
