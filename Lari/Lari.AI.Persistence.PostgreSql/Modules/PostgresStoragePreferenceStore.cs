using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Modules;

/// <summary>
/// PostgreSQL-backed <see cref="IStoragePreferenceStore"/> (table
/// <c>lari_storage_preferences</c>). <c>tenant_key</c> and <c>usage_key</c>
/// hold the normalized values (<c>Trim().ToLowerInvariant()</c>), so pairs that
/// differ only by case or surrounding whitespace address one row; the record in
/// <c>data</c> keeps its original casing.
/// </summary>
public sealed class PostgresStoragePreferenceStore : PostgresStoreBase, IStoragePreferenceStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_storage_preferences (
            tenant_key TEXT NOT NULL,
            usage_key TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_key, usage_key)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_storage_preferences</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresStoragePreferenceStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>The tenant and usage are trimmed and lower-cased before the lookup.</remarks>
    public async ValueTask<StoragePreferenceRecord?> GetAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_storage_preferences WHERE tenant_key = $1 AND usage_key = $2",
            connection)
        {
            Parameters = { new() { Value = Normalize(tenantId) }, new() { Value = Normalize(usage) } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Deserialize<StoragePreferenceRecord>(reader.GetString(0))
            : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by the normalized usage key with the <c>C</c> collation.</remarks>
    public async ValueTask<IReadOnlyList<StoragePreferenceRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_storage_preferences
            WHERE tenant_key = $1
            ORDER BY usage_key COLLATE "C"
            """,
            connection)
        {
            Parameters = { new() { Value = Normalize(tenantId) } }
        };

        var results = new List<StoragePreferenceRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<StoragePreferenceRecord>(reader.GetString(0)));
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>An upsert keyed by the normalized tenant and usage; the record is stored with its original casing.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <c>null</c>.</exception>
    public async ValueTask UpsertAsync(
        StoragePreferenceRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_storage_preferences (tenant_key, usage_key, data)
            VALUES ($1, $2, $3)
            ON CONFLICT (tenant_key, usage_key)
            DO UPDATE SET data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = Normalize(record.TenantId) },
                new() { Value = Normalize(record.Usage) },
                JsonbParameter(Serialize(record))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The tenant and usage are trimmed and lower-cased before the delete.</remarks>
    public async ValueTask<bool> DeleteAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_storage_preferences WHERE tenant_key = $1 AND usage_key = $2",
            connection)
        {
            Parameters = { new() { Value = Normalize(tenantId) }, new() { Value = Normalize(usage) } }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
