using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Billing;

/// <summary>Durable <see cref="IEmbeddingUsageStore"/>: an append-only ledger with the filter columns indexed.</summary>
public sealed class PostgresEmbeddingUsageStore : PostgresStoreBase, IEmbeddingUsageStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_embedding_usage (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NULL,
            agent_id TEXT NULL,
            recorded_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        DROP INDEX IF EXISTS ix_lari_embedding_usage_tenant;
        CREATE INDEX IF NOT EXISTS ix_lari_embedding_usage_page ON lari_embedding_usage (tenant_id, recorded_at, id);
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_embedding_usage</c> table and its indexes are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresEmbeddingUsageStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>The record is stored as JSONB under the tenant, user, agent and time columns; <c>ON CONFLICT DO NOTHING</c> silently ignores a record whose id already exists.</remarks>
    public async ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_embedding_usage (id, tenant_id, user_id, agent_id, recorded_at, data) VALUES (@id, @tenant, @user, @agent, @at, @data) "
            // Embedding records carry no idempotency key: a replay is recognised by the primary key (the record id) only.
            + "ON CONFLICT DO NOTHING",
            connection);
        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.AddWithValue("tenant", record.TenantId);
        command.Parameters.AddWithValue("user", (object?)record.UserId ?? DBNull.Value);
        command.Parameters.AddWithValue("agent", (object?)record.AgentId ?? DBNull.Value);
        command.Parameters.AddWithValue("at", record.Timestamp.UtcDateTime);
        var data = JsonbParameter(Serialize(record));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Oldest first; <paramref name="since"/> is inclusive and <paramref name="until"/> is inclusive; a null filter does not narrow. The limit is passed to the database as given.</remarks>
    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
        string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
        int limit = 5000, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_embedding_usage
            WHERE tenant_id = @tenant
              AND (@user::text IS NULL OR user_id = @user::text)
              AND (@agent::text IS NULL OR agent_id = @agent::text)
              AND (@since::timestamptz IS NULL OR recorded_at >= @since::timestamptz)
              AND (@until::timestamptz IS NULL OR recorded_at <= @until::timestamptz)
            ORDER BY recorded_at LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", (object?)userId ?? DBNull.Value);
        command.Parameters.AddWithValue("agent", (object?)agentId ?? DBNull.Value);
        command.Parameters.AddWithValue("since", (object?)since?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("until", (object?)until?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var records = new List<EmbeddingUsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Deserialize<EmbeddingUsageRecord>(reader.GetString(0)));
        return records;
    }

    /// <inheritdoc />
    /// <remarks>Rows of the tenant whose <c>BrandId</c> equals <paramref name="brandId"/> exactly (read from the stored document, so a row written before the field existed has none and never matches), oldest first.</remarks>
    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListByBrandAsync(
        string tenantId, string brandId, DateTimeOffset? since = null, DateTimeOffset? until = null,
        int limit = 5000, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(ListByBrandSql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("brand", brandId);
        command.Parameters.AddWithValue("since", (object?)since?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("until", (object?)until?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var records = new List<EmbeddingUsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Deserialize<EmbeddingUsageRecord>(reader.GetString(0)));
        return records;
    }

    /// <summary>The statement of <see cref="ListByBrandAsync"/>.</summary>
    internal const string ListByBrandSql =
        "SELECT data FROM lari_embedding_usage WHERE tenant_id = @tenant AND data->>'BrandId' = @brand "
        + "AND (@since::timestamptz IS NULL OR recorded_at >= @since::timestamptz) "
        + "AND (@until::timestamptz IS NULL OR recorded_at <= @until::timestamptz) ORDER BY recorded_at LIMIT @limit";

    /// <summary>The statement of <see cref="SumCostByRunAsync"/>: the time window first (served by the tenant and time index), then the runs.</summary>
    internal const string RunCostSql =
        "SELECT data->>'RunId', COALESCE(NULLIF(trim(data->>'Currency'), ''), 'USD'), sum((data->>'Cost')::numeric), "
        + "bool_or(COALESCE((data->>'IsEstimated')::boolean, false)) FROM lari_embedding_usage "
        + "WHERE tenant_id = @tenant AND recorded_at >= @since AND recorded_at <= @until AND data->>'RunId' = ANY(@runs) AND data->>'Cost' IS NOT NULL "
        + "GROUP BY 1, 2";

    /// <inheritdoc />
    /// <remarks>
    /// Sums the priced entries (those with a cost) of the given runs inside the time window, grouped by run and currency (a missing currency counts as
    /// <c>USD</c>); the estimate flag is true when any summed entry is an estimate. Returns an empty list without querying when no run id is given.
    /// </remarks>
    public async ValueTask<IReadOnlyList<RunCostSummary>> SumCostByRunAsync(
        string tenantId, IReadOnlyCollection<string> runIds, DateTimeOffset since, DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(RunCostSql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("since", since.UtcDateTime);
        command.Parameters.AddWithValue("until", until.UtcDateTime);
        command.Parameters.Add(new NpgsqlParameter("runs", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text) { Value = runIds.ToArray() });
        var sums = new List<RunCostSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sums.Add(new RunCostSummary(reader.GetString(0), reader.GetString(1), reader.GetDecimal(2), reader.GetBoolean(3)));
        }

        return sums;
    }

    /// <inheritdoc />
    /// <remarks>Keyset paging ordered by recorded time and id; the cursor timestamp is truncated to the microsecond precision of the column before it is compared.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageSize"/> is less than 1.</exception>
    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
        string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        // Only the predicates that apply are written, so the planner can use (tenant_id, recorded_at, id) for the range and the order.
        var sql = new System.Text.StringBuilder("SELECT data FROM lari_embedding_usage WHERE tenant_id = @tenant");
        await using var command = new NpgsqlCommand();
        command.Parameters.AddWithValue("tenant", tenantId);
        if (since is not null)
        {
            sql.Append(" AND recorded_at >= @since");
            command.Parameters.AddWithValue("since", since.Value.UtcDateTime);
        }

        if (until is not null)
        {
            sql.Append(" AND recorded_at <= @until");
            command.Parameters.AddWithValue("until", until.Value.UtcDateTime);
        }

        if (after is not null)
        {
            // The column keeps microseconds while the record in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (recorded_at, id) > (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY recorded_at, id LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var records = new List<EmbeddingUsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Deserialize<EmbeddingUsageRecord>(reader.GetString(0)));
        return records;
    }

    // ---- rollups, sums and maintenance (the aggregation runs in the database; the rules are those of UsageRollupFold) ----

    /// <summary>The dimension of a text column: trimmed, "" when blank or missing.</summary>
    private const string NoneIfBlank = "COALESCE(NULLIF(btrim({0}), ''), '')";

    private static readonly string CurrencyExpression = "COALESCE(NULLIF(btrim(data->>'Currency'), ''), 'USD')";

    private static readonly string LedgerAggregateSql = $"""
        SELECT (recorded_at AT TIME ZONE 'UTC')::date                                AS day,
               {string.Format(NoneIfBlank, "user_id")}                               AS user_id,
               {string.Format(NoneIfBlank, "agent_id")}                              AS agent_id,
               {string.Format(NoneIfBlank, "data->>'ModuleName'")}                   AS provider,
               {string.Format(NoneIfBlank, "data->>'Model'")}                        AS model,
               (data->>'Purpose')::int                                               AS purpose,
               {string.Format(NoneIfBlank, "data->>'Executor'")}                     AS executor,
               CASE WHEN (data->>'Purpose')::int = @generationUnpriced
                    THEN {string.Format(NoneIfBlank, "data->>'Collection'")} ELSE '' END AS operation,
               {CurrencyExpression}                                                  AS currency,
               count(*)                                                              AS calls,
               COALESCE(sum((data->>'Tokens')::bigint), 0)                           AS tokens,
               COALESCE(sum((data->>'InputTokens')::bigint), 0)                      AS input_tokens,
               COALESCE(sum((data->>'OutputTokens')::bigint), 0)                     AS output_tokens,
               COALESCE(sum((data->>'CacheReadTokens')::bigint), 0)                  AS cache_read_tokens,
               COALESCE(sum((data->>'CacheWriteTokens')::bigint), 0)                 AS cache_write_tokens,
               COALESCE(sum((data->>'CacheWrite1hTokens')::bigint), 0)               AS cache_write_1h_tokens,
               COALESCE(sum((data->>'ReasoningTokens')::bigint), 0)                  AS reasoning_tokens,
               COALESCE(sum((data->>'Cost')::numeric), 0)                            AS cost,
               count(*) FILTER (WHERE data->>'Cost' IS NULL)                         AS unpriced_calls,
               count(*) FILTER (WHERE COALESCE((data->>'UsageUnavailable')::boolean, false)) AS unavailable_calls,
               count(*) FILTER (WHERE COALESCE((data->>'IsEstimated')::boolean, false))      AS estimated_calls,
               count(*) FILTER (WHERE COALESCE((data->>'IsPartial')::boolean, false))        AS partial_calls,
               COALESCE(max(NULLIF(btrim(data->>'AgentName'), '') COLLATE "C"), '')          AS agent_name
        FROM lari_embedding_usage
        WHERE tenant_id = @tenant AND recorded_at >= @from AND recorded_at < @to
        GROUP BY 1, 2, 3, 4, 5, 6, 7, 8, 9
        """;

    /// <inheritdoc />
    /// <remarks>The grouping runs in the database, so <paramref name="maxRows"/> is not applied and the result is never marked truncated. The window is <paramref name="since"/> inclusive to <paramref name="untilExclusive"/> exclusive, grouped by UTC day and dimensions.</remarks>
    public async ValueTask<UsageAggregateResult> AggregateAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        // The grouping happens in the database; the number of result rows is bounded by days x dimension tuples, so maxRows does not apply.
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(LedgerAggregateSql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", since.UtcDateTime);
        command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
        command.Parameters.AddWithValue("generationUnpriced", (int)EmbeddingUsagePurpose.GenerationUnpriced);
        var rows = new List<UsageRollupRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new UsageRollupRow(
                tenantId, reader.GetFieldValue<DateOnly>(0), UsageRollupKind.Ledger,
                reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt32(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                new UsageMeasures(
                    Calls: reader.GetInt64(9), Tokens: reader.GetInt64(10), InputTokens: reader.GetInt64(11),
                    OutputTokens: reader.GetInt64(12), CacheReadTokens: reader.GetInt64(13), CacheWriteTokens: reader.GetInt64(14),
                    CacheWrite1hTokens: reader.GetInt64(15), ReasoningTokens: reader.GetInt64(16), Cost: reader.GetDecimal(17),
                    UnpricedCalls: reader.GetInt64(18), UnavailableCalls: reader.GetInt64(19),
                    EstimatedCalls: reader.GetInt64(20), PartialCalls: reader.GetInt64(21)))
            {
                AgentName = reader.GetString(22)
            });
        }

        return new UsageAggregateResult(UsageRollupFold.Ordered(rows), Truncated: false);
    }

    private static readonly string ReconciliationSql = $"""
        SELECT COALESCE(NULLIF(btrim(data->>'RootRunId'), ''), NULLIF(btrim(data->>'RunId'), ''), '') AS run_key,
               (data->>'Purpose')::int                                                               AS purpose,
               {CurrencyExpression}                                                                  AS currency,
               COALESCE(sum((data->>'Cost')::numeric), 0)                                            AS cost,
               count(*)                                                                              AS calls,
               count(*) FILTER (WHERE data->>'Cost' IS NULL)                                         AS unpriced_calls
        FROM lari_embedding_usage
        WHERE tenant_id = @tenant AND recorded_at >= @from AND recorded_at < @to
        GROUP BY 1, 2, 3
        """;

    /// <inheritdoc />
    /// <remarks>The grouping runs in the database, so <paramref name="maxRows"/> is not applied and the result is never marked truncated.</remarks>
    public async ValueTask<UsageReconciliationAggregate> AggregateForReconciliationAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(ReconciliationSql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", since.UtcDateTime);
        command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
        var rows = new List<UsageReconciliationRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new UsageReconciliationRow(
                reader.GetString(0), (EmbeddingUsagePurpose)reader.GetInt32(1), reader.GetString(2), reader.GetDecimal(3),
                reader.GetInt64(4), reader.GetInt64(5)));
        }

        return new UsageReconciliationAggregate(UsageReconciliationFold.Ordered(rows), Truncated: false);
    }

    private static string BuildSumSql(string predicate) => $"""
        SELECT {string.Format(NoneIfBlank, "user_id")}, {string.Format(NoneIfBlank, "agent_id")}, {CurrencyExpression},
               COALESCE(sum((data->>'Tokens')::bigint), 0), COALESCE(sum((data->>'Cost')::numeric), 0),
               COALESCE(sum((data->>'CacheReadTokens')::bigint), 0), COALESCE(sum((data->>'CacheWriteTokens')::bigint), 0)
        FROM lari_embedding_usage
        WHERE tenant_id = @tenant
          AND (@since::timestamptz IS NULL OR recorded_at >= @since::timestamptz)
          AND (@to::timestamptz IS NULL OR recorded_at < @to::timestamptz)
          AND (data->>'Purpose')::int <> @generationUnpriced{predicate}
        GROUP BY 1, 2, 3
        """;

    /// <summary>The statement of <see cref="SumAsync"/>.</summary>
    internal static readonly string SumSql = BuildSumSql(string.Empty);

    /// <summary>The statement of <see cref="SumByBrandAsync"/>: <see cref="SumSql"/> narrowed to one brand.</summary>
    internal static readonly string SumByBrandSql = BuildSumSql(" AND data->>'BrandId' = @brand");

    /// <inheritdoc />
    /// <remarks>Totals of tokens and cost per user, agent and currency over the window (<paramref name="untilExclusive"/> is exclusive); entries whose purpose is <c>GenerationUnpriced</c> are left out, and blank user or agent become <c>null</c>.</remarks>
    public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumAsync(
        string tenantId, DateTimeOffset? since = null, DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
        => SumMatchingAsync(SumSql, tenantId, null, since, untilExclusive, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The <see cref="SumAsync"/> totals of the entries whose <c>BrandId</c> equals <paramref name="brandId"/> exactly (compared as written, like <see cref="ListByBrandAsync"/>).</remarks>
    public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumByBrandAsync(
        string tenantId, string brandId, DateTimeOffset? since = null, DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        return SumMatchingAsync(SumByBrandSql, tenantId, brandId, since, untilExclusive, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<UsageLedgerTotal>> SumMatchingAsync(
        string sql, string tenantId, string? brandId, DateTimeOffset? since, DateTimeOffset? untilExclusive,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        if (brandId is not null) command.Parameters.AddWithValue("brand", brandId);
        command.Parameters.AddWithValue("since", (object?)since?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("to", (object?)untilExclusive?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("generationUnpriced", (int)EmbeddingUsagePurpose.GenerationUnpriced);
        var totals = new List<UsageLedgerTotal>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var user = reader.GetString(0);
            var agent = reader.GetString(1);
            totals.Add(new UsageLedgerTotal(
                user.Length == 0 ? null : user, agent.Length == 0 ? null : agent, reader.GetString(2), reader.GetInt64(3), reader.GetDecimal(4),
                reader.GetInt64(5), reader.GetInt64(6)));
        }

        return totals;
    }

    /// <inheritdoc />
    /// <remarks>Entry counts per UTC day over the window (<paramref name="untilExclusive"/> exclusive), ordered by day.</remarks>
    public async ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT (recorded_at AT TIME ZONE 'UTC')::date AS day, count(*)
            FROM lari_embedding_usage
            WHERE tenant_id = @tenant AND recorded_at >= @from AND recorded_at < @to
            GROUP BY 1 ORDER BY 1
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", since.UtcDateTime);
        command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
        var counts = new List<UsageDayCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) counts.Add(new UsageDayCount(reader.GetFieldValue<DateOnly>(0), reader.GetInt64(1)));
        return counts;
    }

    /// <inheritdoc />
    /// <remarks>Reads the first and last entries by recorded time and id (two index lookups); <c>null</c> when the tenant has no entries.</remarks>
    public async ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        // The first and the last entry of (tenant_id, recorded_at, id): two index lookups, whatever the size of the table.
        async Task<EmbeddingUsageRecord?> EdgeAsync(string order)
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                $"SELECT data FROM lari_embedding_usage WHERE tenant_id = @tenant ORDER BY recorded_at {order}, id {order} LIMIT 1", connection);
            command.Parameters.AddWithValue("tenant", tenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? Deserialize<EmbeddingUsageRecord>(reader.GetString(0)) : null;
        }

        var oldest = await EdgeAsync("ASC");
        if (oldest is null) return null;
        var newest = await EdgeAsync("DESC");
        return new UsageLedgerBounds(oldest.Timestamp, (newest ?? oldest).Timestamp);
    }

    /// <inheritdoc />
    /// <remarks>Merges <c>Cost</c>, <c>Currency</c> and <c>RepricedAt</c> into the JSON of the matching entries of the tenant, in batches of 1000. Returns the number of rows updated.</remarks>
    public async ValueTask<int> UpdateCostsAsync(
        string tenantId, IReadOnlyList<UsageCostUpdate> updates, DateTimeOffset repricedAt, CancellationToken cancellationToken = default)
    {
        var changed = 0;
        foreach (var batch in updates.Chunk(1000))
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                """
                UPDATE lari_embedding_usage AS t
                SET data = t.data || jsonb_build_object('Cost', u.cost, 'Currency', u.currency, 'RepricedAt', @at::text)
                FROM unnest(@ids::uuid[], @costs::numeric[], @currencies::text[]) AS u(id, cost, currency)
                WHERE t.id = u.id AND t.tenant_id = @tenant
                """,
                connection);
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("at", repricedAt.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("ids", batch.Select(update => update.Id).ToArray());
            command.Parameters.AddWithValue("costs", batch.Select(update => update.Cost).ToArray());
            command.Parameters.AddWithValue("currencies", batch.Select(update => update.Currency).ToArray());
            changed += await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return changed;
    }

    /// <inheritdoc />
    /// <remarks>Deletes at most <paramref name="limit"/> of the oldest entries recorded before <paramref name="before"/>; returns 0 without querying when <paramref name="limit"/> is zero or negative.</remarks>
    public async ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            DELETE FROM lari_embedding_usage WHERE id IN (
                SELECT id FROM lari_embedding_usage WHERE tenant_id = @tenant AND recorded_at < @before
                ORDER BY recorded_at, id LIMIT @limit)
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("before", before.UtcDateTime);
        command.Parameters.AddWithValue("limit", limit);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteByIds => true;

    /// <inheritdoc />
    /// <remarks>One delete of the tenant's entries with these ids; an empty list runs no statement.</remarks>
    public async ValueTask<int> DeleteByIdsAsync(string tenantId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_embedding_usage WHERE tenant_id = @tenant AND id = ANY(@ids)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Durable <see cref="IGenerationUsageStore"/>: an append-only ledger with the filter columns indexed.</summary>
public sealed class PostgresGenerationUsageStore : PostgresStoreBase, IGenerationUsageStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_generation_usage (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NULL,
            provider TEXT NULL,
            recorded_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL,
            variant TEXT NULL
        );
        DROP INDEX IF EXISTS ix_lari_generation_usage_tenant;
        CREATE INDEX IF NOT EXISTS ix_lari_generation_usage_page ON lari_generation_usage (tenant_id, recorded_at, id);
        ALTER TABLE lari_generation_usage ADD COLUMN IF NOT EXISTS idempotency_key TEXT NULL;
        ALTER TABLE lari_generation_usage ADD COLUMN IF NOT EXISTS variant TEXT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_generation_usage_idem ON lari_generation_usage (tenant_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_generation_usage</c> table and its indexes are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresGenerationUsageStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>
    /// A default timestamp is replaced by the current UTC time and a blank idempotency key by <c>null</c>. <c>ON CONFLICT DO NOTHING</c> makes a replay (same id, or same tenant and
    /// idempotency key) a no-op.
    /// </remarks>
    public async ValueTask RecordAsync(GenerationUsageRecord record, CancellationToken cancellationToken = default)
    {
        if (record.Timestamp == default) record = record with { Timestamp = DateTimeOffset.UtcNow };
        if (string.IsNullOrWhiteSpace(record.IdempotencyKey)) record = record with { IdempotencyKey = null };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_generation_usage (id, tenant_id, user_id, provider, recorded_at, data, idempotency_key, variant) VALUES (@id, @tenant, @user, @provider, @at, @data, @idem, @variant) "
            // No conflict target: the clause covers both the primary key and the (tenant, idempotency key) index.
            + "ON CONFLICT DO NOTHING",
            connection);
        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.AddWithValue("tenant", record.TenantId);
        command.Parameters.AddWithValue("user", (object?)record.UserId ?? DBNull.Value);
        command.Parameters.AddWithValue("provider", (object?)record.LineItem.ProviderName ?? DBNull.Value);
        command.Parameters.AddWithValue("at", record.Timestamp.UtcDateTime);
        command.Parameters.AddWithValue("idem", (object?)record.IdempotencyKey ?? DBNull.Value);
        command.Parameters.AddWithValue("variant", (object?)record.Variant ?? DBNull.Value);
        var data = JsonbParameter(Serialize(record));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>One transaction: the unpriced row is deleted (by id, tenant and the unpriced flag) and, only when it existed, the replacements are inserted (a replay is a no-op).</remarks>
    public async ValueTask<bool> ReplaceUnpricedAsync(
        string tenantId, Guid unpricedId, IReadOnlyList<GenerationUsageRecord> replacements, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var delete = new NpgsqlCommand(
            "DELETE FROM lari_generation_usage WHERE id = @id AND tenant_id = @tenant AND data->>'Unpriced' = 'true'", connection, transaction))
        {
            delete.Parameters.AddWithValue("id", unpricedId);
            delete.Parameters.AddWithValue("tenant", tenantId);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) == 0) return false;
        }

        foreach (var original in replacements)
        {
            var record = original.Timestamp == default ? original with { Timestamp = DateTimeOffset.UtcNow } : original;
            if (string.IsNullOrWhiteSpace(record.IdempotencyKey)) record = record with { IdempotencyKey = null };
            await using var insert = new NpgsqlCommand(
                "INSERT INTO lari_generation_usage (id, tenant_id, user_id, provider, recorded_at, data, idempotency_key, variant) VALUES (@id, @tenant, @user, @provider, @at, @data, @idem, @variant) ON CONFLICT DO NOTHING",
                connection, transaction);
            insert.Parameters.AddWithValue("id", record.Id);
            insert.Parameters.AddWithValue("tenant", record.TenantId);
            insert.Parameters.AddWithValue("user", (object?)record.UserId ?? DBNull.Value);
            insert.Parameters.AddWithValue("provider", (object?)record.LineItem.ProviderName ?? DBNull.Value);
            insert.Parameters.AddWithValue("at", record.Timestamp.UtcDateTime);
            insert.Parameters.AddWithValue("idem", (object?)record.IdempotencyKey ?? DBNull.Value);
            insert.Parameters.AddWithValue("variant", (object?)record.Variant ?? DBNull.Value);
            var data = JsonbParameter(Serialize(record));
            data.ParameterName = "data";
            insert.Parameters.Add(data);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Oldest first; <paramref name="since"/> and <paramref name="until"/> are both inclusive; a null filter does not narrow. The limit is passed to the database as given.</remarks>
    public async ValueTask<IReadOnlyList<GenerationUsageRecord>> ListAsync(
        string tenantId, string? userId = null, string? providerName = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
        int limit = 5_000, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT data FROM lari_generation_usage
            WHERE tenant_id = @tenant
              AND (@user::text IS NULL OR user_id = @user::text)
              AND (@provider::text IS NULL OR provider = @provider::text)
              AND (@since::timestamptz IS NULL OR recorded_at >= @since::timestamptz)
              AND (@until::timestamptz IS NULL OR recorded_at <= @until::timestamptz)
            ORDER BY recorded_at LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", (object?)userId ?? DBNull.Value);
        command.Parameters.AddWithValue("provider", (object?)providerName ?? DBNull.Value);
        command.Parameters.AddWithValue("since", (object?)since?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("until", (object?)until?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var records = new List<GenerationUsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Deserialize<GenerationUsageRecord>(reader.GetString(0)));
        return records;
    }

    /// <inheritdoc />
    /// <remarks>Total cost per user, agent and currency (a missing currency counts as <c>USD</c>, a missing total as 0); both bounds are inclusive.</remarks>
    public async ValueTask<IReadOnlyList<GenerationUsageTotal>> SumAsync(
        string tenantId, DateTimeOffset? since = null, DateTimeOffset? until = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT user_id, data->>'AgentId', data->'LineItem'->>'Currency', SUM((data->'LineItem'->>'TotalCost')::numeric)
            FROM lari_generation_usage
            WHERE tenant_id = @tenant
              AND (@since::timestamptz IS NULL OR recorded_at >= @since::timestamptz)
              AND (@until::timestamptz IS NULL OR recorded_at <= @until::timestamptz)
            GROUP BY 1, 2, 3
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("since", (object?)since?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("until", (object?)until?.UtcDateTime ?? DBNull.Value);
        var totals = new List<GenerationUsageTotal>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            totals.Add(new GenerationUsageTotal(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? "USD" : reader.GetString(2),
                reader.IsDBNull(3) ? 0m : reader.GetDecimal(3)));
        }

        return totals;
    }

    /// <inheritdoc />
    /// <remarks>Keyset paging ordered by recorded time and id; the cursor timestamp is truncated to the microsecond precision of the column before it is compared.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageSize"/> is less than 1.</exception>
    public async ValueTask<IReadOnlyList<GenerationUsageRecord>> ListPageAsync(
        string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        // Only the predicates that apply are written, so the planner can use (tenant_id, recorded_at, id) for the range and the order.
        var sql = new System.Text.StringBuilder("SELECT data FROM lari_generation_usage WHERE tenant_id = @tenant");
        await using var command = new NpgsqlCommand();
        command.Parameters.AddWithValue("tenant", tenantId);
        if (since is not null)
        {
            sql.Append(" AND recorded_at >= @since");
            command.Parameters.AddWithValue("since", since.Value.UtcDateTime);
        }

        if (until is not null)
        {
            sql.Append(" AND recorded_at <= @until");
            command.Parameters.AddWithValue("until", until.Value.UtcDateTime);
        }

        if (after is not null)
        {
            // The column keeps microseconds while the record in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (recorded_at, id) > (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY recorded_at, id LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        command.Connection = connection;
        var records = new List<GenerationUsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Deserialize<GenerationUsageRecord>(reader.GetString(0)));
        return records;
    }

    private const string GenerationNone = "COALESCE(NULLIF(btrim({0}), ''), '')";

    private static readonly string GenerationAggregateSql = $"""
        SELECT (recorded_at AT TIME ZONE 'UTC')::date                                       AS day,
               {string.Format(GenerationNone, "user_id")}                                   AS user_id,
               {string.Format(GenerationNone, "data->>'AgentId'")}                          AS agent_id,
               {string.Format(GenerationNone, "data->'LineItem'->>'ProviderName'")}         AS provider,
               {string.Format(GenerationNone, "data->>'ModelId'")}                          AS model,
               {string.Format(GenerationNone, "data->'LineItem'->>'Operation'")}            AS operation,
               COALESCE(NULLIF(btrim(data->'LineItem'->>'Currency'), ''), 'USD')            AS currency,
               count(*)                                                                     AS calls,
               COALESCE(sum((data->'LineItem'->>'Units')::numeric), 0)                      AS units,
               COALESCE(sum((data->'LineItem'->>'TotalCost')::numeric), 0)                  AS cost,
               count(*) FILTER (WHERE data->>'Unpriced' = 'true')                           AS unpriced
        FROM lari_generation_usage
        WHERE tenant_id = @tenant AND recorded_at >= @from AND recorded_at < @to
        GROUP BY 1, 2, 3, 4, 5, 6, 7
        """;

    /// <inheritdoc />
    /// <remarks>The grouping runs in the database, so <paramref name="maxRows"/> is not applied and the result is never marked truncated. The window is <paramref name="since"/> inclusive to <paramref name="untilExclusive"/> exclusive, grouped by UTC day and dimensions.</remarks>
    public async ValueTask<UsageAggregateResult> AggregateAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(GenerationAggregateSql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", since.UtcDateTime);
        command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
        var rows = new List<UsageRollupRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new UsageRollupRow(
                tenantId, reader.GetFieldValue<DateOnly>(0), UsageRollupKind.Generation,
                reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                UsageRollupRow.NoPurpose, string.Empty, reader.GetString(5), reader.GetString(6),
                new UsageMeasures(Calls: reader.GetInt64(7), Cost: reader.GetDecimal(9), Units: reader.GetDecimal(8), UnpricedCalls: reader.GetInt64(10))));
        }

        return new UsageAggregateResult(UsageRollupFold.Ordered(rows), Truncated: false);
    }

    /// <inheritdoc />
    /// <remarks>Entry counts per UTC day over the window (<paramref name="untilExclusive"/> exclusive), ordered by day.</remarks>
    public async ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT (recorded_at AT TIME ZONE 'UTC')::date AS day, count(*)
            FROM lari_generation_usage
            WHERE tenant_id = @tenant AND recorded_at >= @from AND recorded_at < @to
            GROUP BY 1 ORDER BY 1
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", since.UtcDateTime);
        command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
        var counts = new List<UsageDayCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) counts.Add(new UsageDayCount(reader.GetFieldValue<DateOnly>(0), reader.GetInt64(1)));
        return counts;
    }

    /// <inheritdoc />
    /// <remarks>Deletes at most <paramref name="limit"/> of the oldest entries recorded before <paramref name="before"/>; returns 0 without querying when <paramref name="limit"/> is zero or negative.</remarks>
    public async ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            DELETE FROM lari_generation_usage WHERE id IN (
                SELECT id FROM lari_generation_usage WHERE tenant_id = @tenant AND recorded_at < @before
                ORDER BY recorded_at, id LIMIT @limit)
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("before", before.UtcDateTime);
        command.Parameters.AddWithValue("limit", limit);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteByIds => true;

    /// <inheritdoc />
    /// <remarks>One delete of the tenant's entries with these ids; an empty list runs no statement.</remarks>
    public async ValueTask<int> DeleteByIdsAsync(string tenantId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return 0;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_generation_usage WHERE tenant_id = @tenant AND id = ANY(@ids)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// Durable host-global <see cref="IEmbeddingPricingOverrideStore"/>. Configuration seeds are inserted only when their id is
/// absent (on first use), so an administrator's edits stay authoritative across restarts; (provider, model) is unique ignoring case.
/// </summary>
public sealed class PostgresEmbeddingPricingOverrideStore : PostgresStoreBase, IEmbeddingPricingOverrideStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_embedding_pricing_overrides (
            id UUID PRIMARY KEY,
            provider TEXT NOT NULL,
            model_name TEXT NOT NULL,
            data JSONB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_embedding_pricing_model
            ON lari_embedding_pricing_overrides (lower(provider), lower(model_name));
        """;

    private readonly IReadOnlyList<EmbeddingPricingOverride> _initialOverrides;
    private readonly SemaphoreSlim _seedLock = new(1, 1);
    private volatile bool _seeded;

    /// <summary>Creates the store over the given data source; the <c>lari_embedding_pricing_overrides</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="initialOverrides">Configuration seeds inserted on first use when their id is not already stored (an existing row is never overwritten); none when <c>null</c>.</param>
    public PostgresEmbeddingPricingOverrideStore(NpgsqlDataSource dataSource, IEnumerable<EmbeddingPricingOverride>? initialOverrides = null)
        : base(dataSource, CreateTableSql) => _initialOverrides = (initialOverrides ?? []).ToArray();

    private async ValueTask<NpgsqlConnection> OpenSeededAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenConnectionAsync(cancellationToken);
        if (_seeded) return connection;
        try
        {
            await _seedLock.WaitAsync(cancellationToken);
            try
            {
                if (!_seeded)
                {
                    foreach (var seed in _initialOverrides) await InsertIfAbsentAsync(connection, seed, cancellationToken);
                    _seeded = true;
                }
            }
            finally { _seedLock.Release(); }
        }
        catch
        {
            // The caller never receives the connection when seeding fails or is cancelled, so it must not leak.
            await connection.DisposeAsync();
            throw;
        }

        return connection;
    }

    private static async Task InsertIfAbsentAsync(NpgsqlConnection connection, EmbeddingPricingOverride value, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_embedding_pricing_overrides (id, provider, model_name, data) VALUES (@id, @provider, @model, @data) ON CONFLICT DO NOTHING",
            connection);
        Bind(command, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Bind(NpgsqlCommand command, EmbeddingPricingOverride value)
    {
        command.Parameters.AddWithValue("id", value.Id);
        command.Parameters.AddWithValue("provider", value.Provider);
        command.Parameters.AddWithValue("model", value.ModelName);
        var data = JsonbParameter(Serialize(value));
        data.ParameterName = "data";
        command.Parameters.Add(data);
    }

    /// <inheritdoc />
    /// <remarks>Seeds are inserted before the first read.</remarks>
    public async Task<EmbeddingPricingOverride?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_embedding_pricing_overrides WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<EmbeddingPricingOverride>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by provider and then model name, both case-insensitively.</remarks>
    public async Task<IReadOnlyList<EmbeddingPricingOverride>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_embedding_pricing_overrides ORDER BY lower(provider), lower(model_name)", connection);
        var values = new List<EmbeddingPricingOverride>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) values.Add(Deserialize<EmbeddingPricingOverride>(reader.GetString(0)));
        return values;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on the id; a different id with the same provider and model (ignoring case) violates the unique index and the database error propagates.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="pricingOverride"/> is <c>null</c>.</exception>
    public async Task UpsertAsync(EmbeddingPricingOverride pricingOverride, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pricingOverride);
        await using var connection = await OpenSeededAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_embedding_pricing_overrides (id, provider, model_name, data) VALUES (@id, @provider, @model, @data) "
            + "ON CONFLICT (id) DO UPDATE SET provider = EXCLUDED.provider, model_name = EXCLUDED.model_name, data = EXCLUDED.data",
            connection);
        Bind(command, pricingOverride);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_embedding_pricing_overrides WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}

/// <summary>Durable <see cref="IGenerationJobLedger"/>: one row per submitted generation job, keyed by tenant, provider and the provider's request id.</summary>
public sealed class PostgresGenerationJobLedger : PostgresStoreBase, IGenerationJobLedger
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_generation_jobs (
            tenant_id TEXT NOT NULL,
            provider TEXT NOT NULL,
            request_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            model_id TEXT NULL,
            input_images INT NULL,
            submitted_at TIMESTAMPTZ NOT NULL,
            state INT NOT NULL DEFAULT 0,
            fetched_at TIMESTAMPTZ NULL,
            quantity NUMERIC NULL,
            provider_data TEXT NULL,
            provider_data_iv TEXT NULL,
            expires_at TIMESTAMPTZ NULL,
            variant TEXT NULL,
            PRIMARY KEY (tenant_id, provider, request_id)
        );
        ALTER TABLE lari_generation_jobs ADD COLUMN IF NOT EXISTS quantity NUMERIC NULL;
        ALTER TABLE lari_generation_jobs ADD COLUMN IF NOT EXISTS provider_data TEXT NULL;
        ALTER TABLE lari_generation_jobs ADD COLUMN IF NOT EXISTS provider_data_iv TEXT NULL;
        ALTER TABLE lari_generation_jobs ADD COLUMN IF NOT EXISTS expires_at TIMESTAMPTZ NULL;
        ALTER TABLE lari_generation_jobs ADD COLUMN IF NOT EXISTS variant TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_lari_generation_jobs_pending ON lari_generation_jobs (tenant_id, state, submitted_at);
        CREATE INDEX IF NOT EXISTS ix_lari_generation_jobs_stale ON lari_generation_jobs (state, submitted_at);
        CREATE INDEX IF NOT EXISTS ix_lari_generation_jobs_expiry ON lari_generation_jobs (expires_at) WHERE provider_data IS NOT NULL;
        """;

    private const string Columns =
        "tenant_id, provider, request_id, kind, model_id, input_images, submitted_at, state, fetched_at, quantity, provider_data, provider_data_iv, expires_at, variant";

    /// <summary>Creates the store over the given data source; the <c>lari_generation_jobs</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresGenerationJobLedger(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks><c>ON CONFLICT DO NOTHING</c>: a second registration of the same job leaves the first record.</remarks>
    public async ValueTask RegisterAsync(GenerationJobRecord job, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_generation_jobs (" + Columns + ") "
            + "VALUES (@tenant, @provider, @request, @kind, @model, @inputs, @submitted, @state, @fetched, @quantity, @data, @iv, @expires, @variant) ON CONFLICT DO NOTHING",
            connection);
        command.Parameters.AddWithValue("tenant", job.TenantId);
        command.Parameters.AddWithValue("provider", job.ProviderName);
        command.Parameters.AddWithValue("request", job.ProviderRequestId);
        command.Parameters.AddWithValue("kind", job.Kind);
        command.Parameters.AddWithValue("model", (object?)job.ModelId ?? DBNull.Value);
        command.Parameters.AddWithValue("inputs", (object?)job.InputImages ?? DBNull.Value);
        command.Parameters.AddWithValue("submitted", job.SubmittedAt.UtcDateTime);
        command.Parameters.AddWithValue("state", (int)job.State);
        command.Parameters.AddWithValue("fetched", (object?)job.FetchedAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("quantity", (object?)job.Quantity ?? DBNull.Value);
        command.Parameters.AddWithValue("data", (object?)job.ProtectedProviderData ?? DBNull.Value);
        command.Parameters.AddWithValue("iv", (object?)job.ProviderDataIv ?? DBNull.Value);
        command.Parameters.AddWithValue("expires", (object?)job.ExpiresAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("variant", (object?)job.Variant ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<GenerationJobRecord?> GetAsync(
        string tenantId, string providerName, string providerRequestId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT " + Columns + " FROM lari_generation_jobs "
            + "WHERE tenant_id = @tenant AND provider = @provider AND request_id = @request",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("provider", providerName);
        command.Parameters.AddWithValue("request", providerRequestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc />
    public ValueTask<bool> MarkFetchedAsync(
        string tenantId, string providerName, string providerRequestId, DateTimeOffset fetchedAt, CancellationToken cancellationToken = default)
        => CloseAsync(tenantId, providerName, providerRequestId, GenerationJobLedgerState.Fetched, fetchedAt, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Only a pending job changes; the encrypted provider data is cleared with the state.</remarks>
    public async ValueTask<bool> CloseAsync(
        string tenantId, string providerName, string providerRequestId, GenerationJobLedgerState state, DateTimeOffset closedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(state, GenerationJobLedgerState.Pending);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_generation_jobs SET state = @state, fetched_at = @fetched, provider_data = NULL, provider_data_iv = NULL "
            + "WHERE tenant_id = @tenant AND provider = @provider AND request_id = @request AND state = @pending",
            connection);
        command.Parameters.AddWithValue("state", (int)state);
        command.Parameters.AddWithValue("fetched", closedAt.UtcDateTime);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("provider", providerName);
        command.Parameters.AddWithValue("request", providerRequestId);
        command.Parameters.AddWithValue("pending", (int)GenerationJobLedgerState.Pending);
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            return true;
        }

        // Nothing was pending: the job is either already closed (still a success) or unknown.
        await using var exists = new NpgsqlCommand(
            "SELECT 1 FROM lari_generation_jobs WHERE tenant_id = @tenant AND provider = @provider AND request_id = @request", connection);
        exists.Parameters.AddWithValue("tenant", tenantId);
        exists.Parameters.AddWithValue("provider", providerName);
        exists.Parameters.AddWithValue("request", providerRequestId);
        return await exists.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<GenerationJobRecord>> ListStalePendingAsync(
        DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT " + Columns + " FROM lari_generation_jobs WHERE state = @state AND submitted_at < @before ORDER BY submitted_at LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("state", (int)GenerationJobLedgerState.Pending);
        command.Parameters.AddWithValue("before", submittedBefore.UtcDateTime);
        command.Parameters.AddWithValue("limit", limit);
        var jobs = new List<GenerationJobRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(Read(reader));
        return jobs;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ReplaceProviderDataAsync(
        string tenantId, string providerName, string providerRequestId, string expectedCipherText, string cipherText, string iv,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_generation_jobs SET provider_data = @data, provider_data_iv = @iv "
            + "WHERE tenant_id = @tenant AND provider = @provider AND request_id = @request AND state = @pending AND provider_data = @expected",
            connection);
        command.Parameters.AddWithValue("data", cipherText);
        command.Parameters.AddWithValue("iv", iv);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("provider", providerName);
        command.Parameters.AddWithValue("request", providerRequestId);
        command.Parameters.AddWithValue("pending", (int)GenerationJobLedgerState.Pending);
        command.Parameters.AddWithValue("expected", expectedCipherText);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<int> ClearExpiredProviderDataAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_generation_jobs SET provider_data = NULL, provider_data_iv = NULL WHERE expires_at <= @now AND provider_data IS NOT NULL",
            connection);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<GenerationJobRecord>> ListPendingAsync(
        string tenantId, DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT " + Columns + " FROM lari_generation_jobs "
            + "WHERE tenant_id = @tenant AND state = @state AND submitted_at < @before ORDER BY submitted_at LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("state", (int)GenerationJobLedgerState.Pending);
        command.Parameters.AddWithValue("before", submittedBefore.UtcDateTime);
        command.Parameters.AddWithValue("limit", limit);
        var jobs = new List<GenerationJobRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(Read(reader));
        return jobs;
    }

    private static GenerationJobRecord Read(NpgsqlDataReader reader)
        => new GenerationJobRecord(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
            (GenerationJobLedgerState)reader.GetInt32(7),
            reader.IsDBNull(8) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)),
            reader.IsDBNull(9) ? null : reader.GetDecimal(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)),
            reader.IsDBNull(13) ? null : reader.GetString(13))
            .WithoutExpiredProviderData(DateTimeOffset.UtcNow);
}
