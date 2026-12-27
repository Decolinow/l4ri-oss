using System.Text;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// PostgreSQL <see cref="IMemoryAuditStore"/> over <c>lari_memory_audit_log</c>. An entry is a JSONB document under the columns
/// the queries use. <c>deleted_at</c> and <c>detail</c> are changed in place by the redaction statements, so they are
/// authoritative and overlaid on the stored JSON when an entry is read.
/// </summary>
public sealed class PostgresMemoryAuditStore : PostgresStoreBase, IMemoryAuditStore
{
    /// <summary>The stored value of <see cref="MemoryAuditAction.Write"/>, used by the partial expiry index.</summary>
    internal const int WriteAction = (int)MemoryAuditAction.Write;

    private const int SearchAction = (int)MemoryAuditAction.Search;

    // Built from the enum value so the partial index can never drift from MemoryAuditAction.Write.
    private static readonly string CreateTableSql = $"""
        CREATE TABLE IF NOT EXISTS lari_memory_audit_log (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NULL,
            action INT NOT NULL,
            memory_id TEXT NULL,
            recorded_at TIMESTAMPTZ NOT NULL,
            deleted_at TIMESTAMPTZ NULL,
            detail TEXT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_mem_audit_tenant_time ON lari_memory_audit_log (tenant_id, recorded_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_mem_audit_memory ON lari_memory_audit_log (tenant_id, memory_id);
        CREATE INDEX IF NOT EXISTS ix_lari_mem_audit_expiry ON lari_memory_audit_log (tenant_id, recorded_at) WHERE action = {WriteAction} AND deleted_at IS NULL;
        CREATE INDEX IF NOT EXISTS ix_lari_mem_audit_map ON lari_memory_audit_log (tenant_id, user_id, recorded_at DESC) WHERE action = {WriteAction} AND deleted_at IS NULL;
        """;

    private const string Columns = "data, deleted_at, detail";

    /// <summary>Creates the store over the given data source; the <c>lari_memory_audit</c> table and its indexes are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresMemoryAuditStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>A plain insert; the action, time, deletion time and detail are also stored in columns.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <c>null</c>.</exception>
    public async ValueTask RecordAsync(MemoryAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_memory_audit_log (id, tenant_id, user_id, action, memory_id, recorded_at, deleted_at, detail, data)
            VALUES (@id, @tenant, @user, @action, @memory, @recorded, @deleted, @detail, @data)
            """,
            connection);
        command.Parameters.AddWithValue("id", entry.Id);
        command.Parameters.AddWithValue("tenant", entry.TenantId);
        command.Parameters.Add(PostgresSql.Param("user", NpgsqlDbType.Text, entry.UserId));
        command.Parameters.AddWithValue("action", (int)entry.Action);
        command.Parameters.Add(PostgresSql.Param("memory", NpgsqlDbType.Text, entry.MemoryId));
        command.Parameters.Add(PostgresSql.Timestamp("recorded", entry.Timestamp));
        command.Parameters.Add(PostgresSql.Timestamp("deleted", entry.DeletedAt));
        command.Parameters.Add(PostgresSql.Param("detail", NpgsqlDbType.Text, entry.Detail));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(entry)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Newest first, then by entry id; <paramref name="limit"/> is raised to at least 1; <paramref name="userId"/> narrows when not blank.</remarks>
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListAsync(
        string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand { Connection = connection };
        var sql = new StringBuilder($"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", tenantId);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            sql.Append(" AND user_id = @user");
            command.Parameters.AddWithValue("user", userId);
        }

        sql.Append(" ORDER BY recorded_at DESC, id LIMIT @limit");
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        command.CommandText = sql.ToString();
        return await ReadAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Keyset page ordered by <c>(recorded_at, id)</c> descending, strictly after the cursor; <paramref name="userId"/> narrows when not blank.</remarks>
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListPageAsync(
        string tenantId, string? userId, Lari.AI.Core.Billing.Domain.UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand { Connection = connection };
        var sql = new StringBuilder($"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", tenantId);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            sql.Append(" AND user_id = @user");
            command.Parameters.AddWithValue("user", userId);
        }

        if (after is not null)
        {
            // The column keeps microseconds while the entry in data keeps ticks: compare on the stored precision.
            var utc = after.Timestamp.UtcDateTime;
            sql.Append(" AND (recorded_at, id) < (@cts, @cid)");
            command.Parameters.AddWithValue("cts", new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc));
            command.Parameters.AddWithValue("cid", after.Id);
        }

        sql.Append(" ORDER BY recorded_at DESC, id DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", pageSize);
        command.CommandText = sql.ToString();
        return await ReadAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Live <c>Write</c> entries (not marked deleted) of the tenant recorded before <paramref name="olderThan"/>; the order is not specified.</remarks>
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(
        string tenantId, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant AND action = @write AND deleted_at IS NULL AND recorded_at < @cutoff",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("write", WriteAction);
        command.Parameters.Add(PostgresSql.Timestamp("cutoff", olderThan));
        return await ReadAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The same entries as <see cref="ListExpiredWritesAsync"/>, ordered by recorded time then id and paged by the row comparison <c>(recorded_at, id) &gt; (cursor)</c>, so a page reads only its own rows.</remarks>
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesPageAsync(
        string tenantId,
        DateTimeOffset olderThan,
        int limit,
        DateTimeOffset? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand { Connection = connection };
        var sql = new StringBuilder(
            $"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant AND action = @write AND deleted_at IS NULL AND recorded_at < @cutoff");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("write", WriteAction);
        command.Parameters.Add(PostgresSql.Timestamp("cutoff", olderThan));
        if (afterTimestamp is { } after)
        {
            sql.Append(" AND (recorded_at, id) > (@afterAt, @afterId)");
            command.Parameters.Add(PostgresSql.Timestamp("afterAt", after));
            command.Parameters.AddWithValue("afterId", afterId ?? Guid.Empty);
        }

        sql.Append(" ORDER BY recorded_at, id LIMIT @limit");
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        command.CommandText = sql.ToString();
        return await ReadAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Live <c>Write</c> entries only, ordered by recorded time descending then memory id ascending (<c>C</c> collation), paged by the cursor of the query. The stored <c>deleted_at</c> and <c>detail</c> are overlaid on the JSON when read.</remarks>
    public async ValueTask<MemoryMapPage> QueryLiveWritesAsync(
        string tenantId, MemoryMapQuery query, CancellationToken cancellationToken = default)
    {
        var (rows, scanTruncated) = await ScanLiveWritesAsync(tenantId, query, applyCursor: true, cancellationToken);
        return MemoryMapQueryEvaluator.Query(rows, tenantId, query, scanTruncated);
    }

    /// <inheritdoc />
    /// <remarks>A per-user count without other filters (only the date range) is grouped by the database over every live write, most memories first. Any other query is counted over the newest live writes, at most <c>MemoryMapQueryEvaluator.MaximumScan</c>.</remarks>
    public async ValueTask<MemoryMapGroupResult> CountLiveWritesAsync(
        string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, CancellationToken cancellationToken = default)
    {
        if (by == MemoryMapGroupBy.User && string.IsNullOrWhiteSpace(query.UserId) && query.AgentId is null
            && string.IsNullOrWhiteSpace(query.Category) && (query.Tags is null || query.Tags.Count == 0)
            && string.IsNullOrWhiteSpace(query.Text))
        {
            // Counted by the database over every live memory of the tenant, not over the newest rows.
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand { Connection = connection };
            var sql = new StringBuilder(
                "SELECT user_id, count(*) FROM lari_memory_audit_log WHERE tenant_id = @tenant AND action = @write AND deleted_at IS NULL AND user_id IS NOT NULL");
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("write", WriteAction);
            if (query.From is { } from)
            {
                sql.Append(" AND recorded_at >= @from");
                command.Parameters.Add(PostgresSql.Timestamp("from", from));
            }

            if (query.To is { } to)
            {
                sql.Append(" AND recorded_at <= @to");
                command.Parameters.Add(PostgresSql.Timestamp("to", to));
            }

            sql.Append(" GROUP BY user_id ORDER BY count(*) DESC, user_id");
            command.CommandText = sql.ToString();
            var groups = new List<MemoryMapGroup>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                groups.Add(new MemoryMapGroup(reader.GetString(0), (int)reader.GetInt64(1)));
            }

            return new MemoryMapGroupResult(groups);
        }

        var (rows, scanTruncated) = await ScanLiveWritesAsync(tenantId, query, applyCursor: false, cancellationToken);
        return MemoryMapQueryEvaluator.Count(rows, tenantId, query, by, scanTruncated);
    }

    /// <summary>The newest live writes of the tenant (of the user, inside the date range and after the cursor when set), at most <see cref="MemoryMapQueryEvaluator.MaximumScan"/>; the evaluator applies the rest of the filters.</summary>
    private async Task<(IReadOnlyList<MemoryAuditEntry> Rows, bool Truncated)> ScanLiveWritesAsync(
        string tenantId, MemoryMapQuery query, bool applyCursor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand { Connection = connection };
        var sql = new StringBuilder(
            $"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant AND action = @write AND deleted_at IS NULL");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("write", WriteAction);
        if (!string.IsNullOrWhiteSpace(query.UserId))
        {
            sql.Append(" AND user_id = @user");
            command.Parameters.AddWithValue("user", query.UserId);
        }

        if (query.From is { } from)
        {
            sql.Append(" AND recorded_at >= @from");
            command.Parameters.Add(PostgresSql.Timestamp("from", from));
        }

        if (query.To is { } to)
        {
            sql.Append(" AND recorded_at <= @to");
            command.Parameters.Add(PostgresSql.Timestamp("to", to));
        }

        if (applyCursor && query.After is { } after)
        {
            // The cursor is (recorded_at, memory id): newest first, then memory id ascending.
            sql.Append(" AND (recorded_at < @afterAt OR (recorded_at = @afterAt AND memory_id COLLATE \"C\" > @afterId))");
            command.Parameters.Add(PostgresSql.Timestamp("afterAt", after.Timestamp));
            command.Parameters.AddWithValue("afterId", after.MemoryId);
        }

        sql.Append(" ORDER BY recorded_at DESC, memory_id COLLATE \"C\" ASC LIMIT @scan");
        command.Parameters.AddWithValue("scan", MemoryMapQueryEvaluator.MaximumScan);
        command.CommandText = sql.ToString();
        var rows = await ReadAsync(command, cancellationToken);
        return (rows, rows.Count >= MemoryMapQueryEvaluator.MaximumScan);
    }

    /// <inheritdoc />
    /// <remarks>The newest <c>Write</c> entry of the memory, whether or not it was marked deleted.</remarks>
    public async ValueTask<MemoryAuditEntry?> GetWriteEntryAsync(
        string tenantId, string memoryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant AND memory_id = @memory AND action = @write ORDER BY recorded_at DESC, deleted_at IS NOT NULL, id LIMIT 1",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("memory", memoryId);
        command.Parameters.AddWithValue("write", WriteAction);
        var entries = await ReadAsync(command, cancellationToken);
        return entries.Count == 0 ? null : entries[0];
    }

    /// <inheritdoc />
    /// <remarks>One query: the newest write entry of each id, kept when it is marked deleted.</remarks>
    public async ValueTask<IReadOnlyCollection<string>> GetDeletedMemoryIdsAsync(
        string tenantId, IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken = default)
    {
        if (memoryIds.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT memory_id FROM (SELECT DISTINCT ON (memory_id) memory_id, deleted_at FROM lari_memory_audit_log " +
            "WHERE tenant_id = @tenant AND memory_id = ANY(@memories) AND action = @write ORDER BY memory_id, recorded_at DESC, deleted_at IS NOT NULL, id) latest " +
            "WHERE deleted_at IS NOT NULL",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("memories", memoryIds.ToArray());
        command.Parameters.AddWithValue("write", WriteAction);
        var deleted = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            deleted.Add(reader.GetString(0));
        }

        return deleted;
    }

    /// <inheritdoc />
    /// <remarks>Marks the not yet redacted <c>Search</c> entries of the tenant (of the user and older than the cutoff when given) as deleted and replaces their detail with the redaction marker; returns the number of rows changed.</remarks>
    public async ValueTask<int> RedactSearchDetailsAsync(
        string tenantId, string? userId, DateTimeOffset? olderThan, DateTimeOffset redactedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand { Connection = connection };
        var sql = new StringBuilder(
            "UPDATE lari_memory_audit_log SET deleted_at = @redactedAt, detail = @detail, data = " + RedactedDataSql + " WHERE tenant_id = @tenant AND action = @search AND deleted_at IS NULL");
        command.Parameters.Add(PostgresSql.Timestamp("redactedAt", redactedAt));
        command.Parameters.AddWithValue("detail", MemoryAuditEntry.RedactedSearchDetail);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("search", SearchAction);
        if (userId is not null)
        {
            sql.Append(" AND user_id = @user");
            command.Parameters.AddWithValue("user", userId);
        }

        if (olderThan is { } cutoff)
        {
            sql.Append(" AND recorded_at < @cutoff");
            command.Parameters.Add(PostgresSql.Timestamp("cutoff", cutoff));
        }

        command.CommandText = sql.ToString();
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Deletes the <c>Search</c> rows of every tenant recorded before the cutoff.</remarks>
    public async ValueTask<int> PurgeSearchEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_memory_audit_log WHERE action = @search AND recorded_at < @cutoff", connection);
        command.Parameters.AddWithValue("search", SearchAction);
        command.Parameters.Add(PostgresSql.Timestamp("cutoff", olderThan));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Sets the deletion time and the deleted detail on the live <c>Write</c> entries of the memory; does nothing when there are none.</remarks>
    public async ValueTask MarkDeletedAsync(
        string tenantId, string memoryId, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_memory_audit_log SET deleted_at = @deletedAt, detail = @detail, data = " + RedactedDataSql + " WHERE tenant_id = @tenant AND memory_id = @memory AND action = @write AND deleted_at IS NULL",
            connection);
        command.Parameters.Add(PostgresSql.Timestamp("deletedAt", deletedAt));
        command.Parameters.AddWithValue("detail", MemoryAuditEntry.DeletedDetail);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("memory", memoryId);
        command.Parameters.AddWithValue("write", WriteAction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Rewrites the JSON of each live <c>Write</c> entry of the memory that does not list the tier; the redaction columns are not touched.</remarks>
    public async ValueTask MarkTierWrittenAsync(
        string tenantId, string memoryId, MemoryTierKind tier, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var select = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_memory_audit_log WHERE tenant_id = @tenant AND memory_id = @memory AND action = @write AND deleted_at IS NULL",
            connection);
        select.Parameters.AddWithValue("tenant", tenantId);
        select.Parameters.AddWithValue("memory", memoryId);
        select.Parameters.AddWithValue("write", WriteAction);
        foreach (var entry in await ReadAsync(select, cancellationToken))
        {
            var updated = entry.WithTier(tier);
            if (ReferenceEquals(updated, entry))
            {
                continue;
            }

            await using var update = new NpgsqlCommand(
                "UPDATE lari_memory_audit_log SET data = @data WHERE tenant_id = @tenant AND id = @id AND deleted_at IS NULL",
                connection);
            update.Parameters.Add(PostgresSql.Jsonb("data", Serialize(updated)));
            update.Parameters.AddWithValue("tenant", tenantId);
            update.Parameters.AddWithValue("id", updated.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // The JSON copy of the entry (the data column) is redacted with the columns: the excerpt is replaced and the tags are dropped, so
    // a raw read of the column or a backup does not hold what the redaction removed.
    private const string RedactedDataSql = "(jsonb_set(data, '{Detail}', to_jsonb(@detail::text)) - 'Tags')";

    /// <summary>
    /// Repairs the rows that were redacted before the JSON copy was redacted too: for every row marked deleted, the excerpt of the JSON
    /// is set to the redacted column and the tags are dropped. Idempotent; returns the number of rows changed.
    /// </summary>
    public async Task<int> RepairRedactedRowsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_memory_audit_log SET data = (jsonb_set(data, '{Detail}', to_jsonb(detail)) - 'Tags') " +
            "WHERE deleted_at IS NOT NULL AND ((data ->> 'Detail') IS DISTINCT FROM detail OR (data - 'Tags') IS DISTINCT FROM data)",
            connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<MemoryAuditEntry>> ReadAsync(
        NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var result = new List<MemoryAuditEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // The columns changed in place by the redaction statements are authoritative over the stored JSON.
            result.Add(Deserialize<MemoryAuditEntry>(reader.GetString(0)) with
            {
                DeletedAt = PostgresSql.ReadNullableTimestamp(reader, 1),
                Detail = PostgresSql.ReadNullableString(reader, 2) ?? string.Empty
            });
        }

        return result;
    }
}
