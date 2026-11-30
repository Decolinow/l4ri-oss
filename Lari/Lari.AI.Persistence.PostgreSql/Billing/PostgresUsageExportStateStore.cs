using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Billing;

/// <summary>
/// Durable <see cref="IUsageExportStateStore"/> in PostgreSQL: <c>lari_usage_export_days</c> (one row per tenant, day and dataset) and
/// <c>lari_usage_export_status</c> (one row per tenant). Saves are upserts, so a second save of the same key replaces the first.
/// </summary>
public sealed class PostgresUsageExportStateStore : PostgresStoreBase, IUsageExportStateStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_usage_export_days (
            tenant_id TEXT NOT NULL, day DATE NOT NULL, dataset SMALLINT NOT NULL, rows BIGINT NOT NULL, parts INT NOT NULL,
            manifest_version INT NOT NULL, exported_at TIMESTAMPTZ NOT NULL, source_rolled_at TIMESTAMPTZ NULL, schema_version INT NOT NULL,
            PRIMARY KEY (tenant_id, day, dataset));
        CREATE TABLE IF NOT EXISTS lari_usage_export_status (
            tenant_id TEXT PRIMARY KEY, last_run_at TIMESTAMPTZ NULL, last_success_at TIMESTAMPTZ NULL, last_error TEXT NULL,
            files_written BIGINT NOT NULL, rows_written BIGINT NOT NULL);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_usage_export_days</c> and <c>lari_usage_export_status</c> tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresUsageExportStateStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>Ordered by day and then dataset.</remarks>
    public async ValueTask<IReadOnlyList<UsageExportDayState>> ListDaysAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT day, dataset, rows, parts, manifest_version, exported_at, source_rolled_at, schema_version
            FROM lari_usage_export_days
            WHERE tenant_id = @tenant AND day >= @from AND day <= @to
            ORDER BY day, dataset
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", from);
        command.Parameters.AddWithValue("to", toInclusive);
        var states = new List<UsageExportDayState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(new UsageExportDayState(
                tenantId, reader.GetFieldValue<DateOnly>(0), (UsageExportDataset)reader.GetInt16(1), reader.GetInt64(2), reader.GetInt32(3),
                reader.GetInt32(4), new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero),
                reader.IsDBNull(6) ? null : new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero), reader.GetInt32(7)));
        }

        return states;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, day, dataset)</c>.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    public async ValueTask SaveDayAsync(UsageExportDayState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_usage_export_days (tenant_id, day, dataset, rows, parts, manifest_version, exported_at, source_rolled_at, schema_version)
            VALUES (@tenant, @day, @dataset, @rows, @parts, @version, @exported, @rolled, @schema)
            ON CONFLICT (tenant_id, day, dataset) DO UPDATE SET
                rows = EXCLUDED.rows, parts = EXCLUDED.parts, manifest_version = EXCLUDED.manifest_version,
                exported_at = EXCLUDED.exported_at, source_rolled_at = EXCLUDED.source_rolled_at, schema_version = EXCLUDED.schema_version
            """,
            connection);
        command.Parameters.AddWithValue("tenant", state.TenantId);
        command.Parameters.AddWithValue("day", state.Day);
        command.Parameters.AddWithValue("dataset", (short)state.Dataset);
        command.Parameters.AddWithValue("rows", state.Rows);
        command.Parameters.AddWithValue("parts", state.Parts);
        command.Parameters.AddWithValue("version", state.ManifestVersion);
        command.Parameters.AddWithValue("exported", state.ExportedAt.UtcDateTime);
        command.Parameters.AddWithValue("rolled", (object?)state.SourceRolledAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("schema", state.SchemaVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Deletes the day rows (all datasets) for the given days; does nothing when the collection is empty.</remarks>
    public async ValueTask InvalidateDaysAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_usage_export_days WHERE tenant_id = @tenant AND day = ANY(@days)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("days", days.Distinct().ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A tenant without a stored status gets an empty status (no run, no success, no error, zero counts).</remarks>
    public async ValueTask<UsageExportStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT last_run_at, last_success_at, last_error, files_written, rows_written FROM lari_usage_export_status WHERE tenant_id = @tenant",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new UsageExportStatus(tenantId, null, null, null, 0, 0);
        return new UsageExportStatus(
            tenantId,
            reader.IsDBNull(0) ? null : new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero),
            reader.IsDBNull(1) ? null : new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4));
    }

    /// <inheritdoc />
    /// <remarks>An upsert on the tenant id.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="status"/> is <c>null</c>.</exception>
    public async ValueTask SaveStatusAsync(UsageExportStatus status, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_usage_export_status (tenant_id, last_run_at, last_success_at, last_error, files_written, rows_written)
            VALUES (@tenant, @run, @success, @error, @files, @rows)
            ON CONFLICT (tenant_id) DO UPDATE SET
                last_run_at = EXCLUDED.last_run_at, last_success_at = EXCLUDED.last_success_at, last_error = EXCLUDED.last_error,
                files_written = EXCLUDED.files_written, rows_written = EXCLUDED.rows_written
            """,
            connection);
        command.Parameters.AddWithValue("tenant", status.TenantId);
        command.Parameters.AddWithValue("run", (object?)status.LastRunAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("success", (object?)status.LastSuccessAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("error", (object?)status.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("files", status.FilesWritten);
        command.Parameters.AddWithValue("rows", status.RowsWritten);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
