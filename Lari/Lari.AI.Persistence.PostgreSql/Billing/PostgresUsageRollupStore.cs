using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Billing;

/// <summary>
/// Durable <see cref="IUsageRollupStore"/> in PostgreSQL. The rows sit in <c>lari_usage_rollups</c> with sentinels (<c>''</c>, <c>-1</c>)
/// instead of NULL, so the composite primary key is a plain key and the <c>(tenant_id, day)</c> lookups use its prefix. The state of a
/// day (row counts, schema version, the dirty flag) is a separate row in <c>lari_usage_rollup_days</c>. <c>NUMERIC</c> is unconstrained so
/// sums are exact like a C# <see cref="decimal"/>. A replace is one transaction: the rows of the day are deleted, the new rows inserted and
/// the day row upserted with <c>dirty = false</c>, so a reader (read committed) sees the old rows or the new ones.
/// </summary>
public sealed class PostgresUsageRollupStore : PostgresStoreBase, IUsageRollupStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_usage_rollup_days (
            tenant_id TEXT NOT NULL, day DATE NOT NULL, schema_version INT NOT NULL,
            ledger_rows BIGINT NOT NULL, generation_rows BIGINT NOT NULL,
            rolled_at TIMESTAMPTZ NOT NULL, dirty BOOLEAN NOT NULL DEFAULT FALSE,
            PRIMARY KEY (tenant_id, day));
        CREATE TABLE IF NOT EXISTS lari_usage_rollups (
            tenant_id TEXT NOT NULL, day DATE NOT NULL, kind SMALLINT NOT NULL,
            user_id TEXT NOT NULL DEFAULT '', agent_id TEXT NOT NULL DEFAULT '', provider TEXT NOT NULL DEFAULT '',
            model TEXT NOT NULL DEFAULT '', purpose INT NOT NULL DEFAULT -1, executor TEXT NOT NULL DEFAULT '',
            operation TEXT NOT NULL DEFAULT '', currency TEXT NOT NULL DEFAULT '',
            calls BIGINT NOT NULL, tokens BIGINT NOT NULL, input_tokens BIGINT NOT NULL, output_tokens BIGINT NOT NULL,
            cache_read_tokens BIGINT NOT NULL, cache_write_tokens BIGINT NOT NULL, cache_write_1h_tokens BIGINT NOT NULL,
            reasoning_tokens BIGINT NOT NULL, cost NUMERIC NOT NULL, unpriced_calls BIGINT NOT NULL, unavailable_calls BIGINT NOT NULL,
            estimated_calls BIGINT NOT NULL, partial_calls BIGINT NOT NULL, sessions BIGINT NOT NULL, units NUMERIC NOT NULL,
            agent_name TEXT NOT NULL DEFAULT '',
            PRIMARY KEY (tenant_id, day, kind, user_id, agent_id, provider, model, purpose, executor, operation, currency));
        CREATE TABLE IF NOT EXISTS lari_usage_rollup_state (
            tenant_id TEXT PRIMARY KEY, last_pass_at TIMESTAMPTZ NULL, last_verification_at TIMESTAMPTZ NULL,
            raw_purged_before DATE NULL, updated_at TIMESTAMPTZ NOT NULL);
        """;

    private const string InsertRowSql = """
        INSERT INTO lari_usage_rollups (
            tenant_id, day, kind, user_id, agent_id, provider, model, purpose, executor, operation, currency,
            calls, tokens, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cache_write_1h_tokens,
            reasoning_tokens, cost, unpriced_calls, unavailable_calls, estimated_calls, partial_calls, sessions, units, agent_name)
        VALUES (
            @tenant, @day, @kind, @user, @agent, @provider, @model, @purpose, @executor, @operation, @currency,
            @calls, @tokens, @input, @output, @cacheRead, @cacheWrite, @cacheWrite1h,
            @reasoning, @cost, @unpriced, @unavailable, @estimated, @partial, @sessions, @units, @agentName)
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_usage_rollup_days</c>, <c>lari_usage_rollups</c> and <c>lari_usage_rollup_state</c> tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresUsageRollupStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>
    /// One transaction: the day row is upserted first (clearing <c>dirty</c>, which also serializes two writers of the same tenant and day), the
    /// existing rows of the day are deleted, and the new rows are inserted in batches of 500.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="day"/> is <c>null</c>.</exception>
    public async ValueTask ReplaceDayAsync(UsageRollupDay day, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(day);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The day row first: its upsert locks the row of this tenant and day until the commit, so two writers of one day (an expired lease, no lock
        // service) run one after the other instead of meeting at the primary key of the rows.
        await using (var upsert = new NpgsqlCommand(
            """
            INSERT INTO lari_usage_rollup_days (tenant_id, day, schema_version, ledger_rows, generation_rows, rolled_at, dirty)
            VALUES (@tenant, @day, @version, @ledger, @generation, @at, FALSE)
            ON CONFLICT (tenant_id, day) DO UPDATE SET
                schema_version = EXCLUDED.schema_version, ledger_rows = EXCLUDED.ledger_rows,
                generation_rows = EXCLUDED.generation_rows, rolled_at = EXCLUDED.rolled_at, dirty = FALSE
            """,
            connection, transaction))
        {
            upsert.Parameters.AddWithValue("tenant", day.TenantId);
            upsert.Parameters.AddWithValue("day", day.Day);
            upsert.Parameters.AddWithValue("version", day.SchemaVersion);
            upsert.Parameters.AddWithValue("ledger", day.LedgerRows);
            upsert.Parameters.AddWithValue("generation", day.GenerationRows);
            upsert.Parameters.AddWithValue("at", day.RolledAt.UtcDateTime);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var delete = new NpgsqlCommand("DELETE FROM lari_usage_rollups WHERE tenant_id = @tenant AND day = @day", connection, transaction))
        {
            delete.Parameters.AddWithValue("tenant", day.TenantId);
            delete.Parameters.AddWithValue("day", day.Day);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var chunk in day.Rows.Chunk(500))
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            foreach (var row in chunk) batch.BatchCommands.Add(InsertRow(row));
            await batch.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Ordered by day.</remarks>
    public async ValueTask<IReadOnlyList<UsageRollupDayState>> ListDayStatesAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT day, schema_version, ledger_rows, generation_rows, rolled_at, dirty
            FROM lari_usage_rollup_days
            WHERE tenant_id = @tenant AND day >= @from AND day <= @to
            ORDER BY day
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", from);
        command.Parameters.AddWithValue("to", toInclusive);
        var states = new List<UsageRollupDayState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(new UsageRollupDayState(
                tenantId, reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3),
                new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero), reader.GetBoolean(5)));
        }

        return states;
    }

    /// <inheritdoc />
    /// <remarks>Returns an empty list without querying when <paramref name="days"/> is empty; rows are ordered by day. The empty-string and <c>-1</c> sentinels of the table are returned as they are stored.</remarks>
    public async ValueTask<IReadOnlyList<UsageRollupRow>> ListRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT day, kind, user_id, agent_id, provider, model, purpose, executor, operation, currency,
                   calls, tokens, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cache_write_1h_tokens,
                   reasoning_tokens, cost, unpriced_calls, unavailable_calls, estimated_calls, partial_calls, sessions, units, agent_name
            FROM lari_usage_rollups
            WHERE tenant_id = @tenant AND day = ANY(@days)
            ORDER BY day
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("days", days.Distinct().ToArray());
        var rows = new List<UsageRollupRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new UsageRollupRow(
                tenantId, reader.GetFieldValue<DateOnly>(0), (UsageRollupKind)reader.GetInt16(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetInt32(6), reader.GetString(7), reader.GetString(8), reader.GetString(9),
                new UsageMeasures(
                    Calls: reader.GetInt64(10), Tokens: reader.GetInt64(11), InputTokens: reader.GetInt64(12),
                    OutputTokens: reader.GetInt64(13), CacheReadTokens: reader.GetInt64(14), CacheWriteTokens: reader.GetInt64(15),
                    CacheWrite1hTokens: reader.GetInt64(16), ReasoningTokens: reader.GetInt64(17), Cost: reader.GetDecimal(18),
                    UnpricedCalls: reader.GetInt64(19), UnavailableCalls: reader.GetInt64(20),
                    EstimatedCalls: reader.GetInt64(21), PartialCalls: reader.GetInt64(22),
                    Sessions: reader.GetInt64(23), Units: reader.GetDecimal(24)))
            {
                AgentName = reader.GetString(25)
            });
        }

        return rows;
    }

    /// <inheritdoc />
    /// <remarks>Updates existing day rows only; a day without a stored state is ignored.</remarks>
    public async ValueTask MarkDirtyAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0) return;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // An UPDATE of existing day rows only: a day with no state is ignored.
        await using var command = new NpgsqlCommand(
            "UPDATE lari_usage_rollup_days SET dirty = TRUE WHERE tenant_id = @tenant AND day = ANY(@days)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("days", days.Distinct().ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A tenant without stored state gets an empty state (no timestamps, <c>default</c> update time).</remarks>
    public async ValueTask<UsageRollupTenantState> GetTenantStateAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT last_pass_at, last_verification_at, raw_purged_before, updated_at FROM lari_usage_rollup_state WHERE tenant_id = @tenant",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new UsageRollupTenantState(tenantId, null, null, null, default);
        return new UsageRollupTenantState(
            tenantId,
            reader.IsDBNull(0) ? null : new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero),
            reader.IsDBNull(1) ? null : new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
            new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero));
    }

    /// <inheritdoc />
    /// <remarks>An upsert on the tenant id.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    public async ValueTask SaveTenantStateAsync(UsageRollupTenantState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_usage_rollup_state (tenant_id, last_pass_at, last_verification_at, raw_purged_before, updated_at)
            VALUES (@tenant, @pass, @verification, @purged, @updated)
            ON CONFLICT (tenant_id) DO UPDATE SET
                last_pass_at = EXCLUDED.last_pass_at, last_verification_at = EXCLUDED.last_verification_at,
                raw_purged_before = EXCLUDED.raw_purged_before, updated_at = EXCLUDED.updated_at
            """,
            connection);
        command.Parameters.AddWithValue("tenant", state.TenantId);
        command.Parameters.AddWithValue("pass", (object?)state.LastPassAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("verification", (object?)state.LastVerificationAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter("purged", NpgsqlTypes.NpgsqlDbType.Date) { Value = (object?)state.RawPurgedBefore ?? DBNull.Value });
        command.Parameters.AddWithValue("updated", state.UpdatedAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static NpgsqlBatchCommand InsertRow(UsageRollupRow row)
    {
        var m = row.Measures;
        var command = new NpgsqlBatchCommand(InsertRowSql);
        var p = command.Parameters;
        p.AddWithValue("tenant", row.TenantId);
        p.AddWithValue("day", row.Day);
        p.AddWithValue("kind", (short)row.Kind);
        p.AddWithValue("user", row.UserId);
        p.AddWithValue("agent", row.AgentId);
        p.AddWithValue("provider", row.Provider);
        p.AddWithValue("model", row.Model);
        p.AddWithValue("purpose", row.Purpose);
        p.AddWithValue("executor", row.Executor);
        p.AddWithValue("operation", row.Operation);
        p.AddWithValue("currency", row.Currency);
        p.AddWithValue("calls", m.Calls);
        p.AddWithValue("tokens", m.Tokens);
        p.AddWithValue("input", m.InputTokens);
        p.AddWithValue("output", m.OutputTokens);
        p.AddWithValue("cacheRead", m.CacheReadTokens);
        p.AddWithValue("cacheWrite", m.CacheWriteTokens);
        p.AddWithValue("cacheWrite1h", m.CacheWrite1hTokens);
        p.AddWithValue("reasoning", m.ReasoningTokens);
        p.AddWithValue("cost", m.Cost);
        p.AddWithValue("unpriced", m.UnpricedCalls);
        p.AddWithValue("unavailable", m.UnavailableCalls);
        p.AddWithValue("estimated", m.EstimatedCalls);
        p.AddWithValue("partial", m.PartialCalls);
        p.AddWithValue("sessions", m.Sessions);
        p.AddWithValue("units", m.Units);
        p.AddWithValue("agentName", row.AgentName);
        return command;
    }
}
