using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>PostgreSQL <see cref="ISystemSettingsStore"/> in <c>lari_system_settings</c>: one JSONB document per tenant id (stored as given, without normalization).</summary>
public sealed class PostgresSystemSettingsStore : PostgresStoreBase, ISystemSettingsStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_system_settings (
            tenant_id TEXT PRIMARY KEY,
            data JSONB NOT NULL
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_system_settings</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresSystemSettingsStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>A tenant without stored settings gets <see cref="LariSystemSettings.CreateDefault"/>; the default is not persisted.</remarks>
    public async ValueTask<LariSystemSettings> GetAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_system_settings WHERE tenant_id = $1", connection)
        {
            Parameters = { new() { Value = tenantId } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return LariSystemSettings.CreateDefault(tenantId);
        }

        return Deserialize<LariSystemSettings>(reader.GetString(0));
    }

    /// <inheritdoc />
    /// <remarks>An upsert on the tenant id.</remarks>
    public async ValueTask UpsertAsync(
        LariSystemSettings settings, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_system_settings (tenant_id, data)
            VALUES ($1, $2)
            ON CONFLICT (tenant_id)
            DO UPDATE SET data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = settings.TenantId },
                JsonbParameter(Serialize(settings))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
