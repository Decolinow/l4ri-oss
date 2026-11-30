using System.Diagnostics;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Statistics;

/// <summary>
/// The PostgreSQL card of the Storage and health view. The tenant part counts the rows of the tenant in <c>lari_embedding_usage</c> and
/// <c>lari_generation_usage</c> (the usage ledger), <c>lari_agent_runs</c> and <c>lari_chat_sessions</c> with their growth per day, served by
/// the tenant and time indexes; the host part reads <c>pg_database_size</c> and the largest relations of <c>pg_stat_user_tables</c>. The
/// stores create their tables on first use, so a table that does not exist yet counts as no rows. Every command carries a timeout; a failure
/// becomes an <c>unavailable</c> card (<c>partial</c> when only the host part failed) with a fixed note, never the driver's message.
/// </summary>
public sealed class PostgresStorageStatisticsSource : IStorageStatisticsSource
{
    /// <summary>Timeout applied to every statistics command when none is configured: 5 seconds.</summary>
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(5);

    internal const int LargestRelations = 5;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeSpan _commandTimeout;
    private readonly ILogger? _logger;

    /// <summary>Creates the statistics source over the given data source.</summary>
    /// <param name="dataSource">The Npgsql data source the queries run on.</param>
    /// <param name="commandTimeout">Timeout of each statistics query; <see cref="DefaultCommandTimeout"/> when <c>null</c>.</param>
    /// <param name="logger">Receives a warning when a statistics query fails; no logging when <c>null</c>.</param>
    public PostgresStorageStatisticsSource(NpgsqlDataSource dataSource, TimeSpan? commandTimeout = null, ILogger<PostgresStorageStatisticsSource>? logger = null)
    {
        _dataSource = dataSource;
        _commandTimeout = commandTimeout ?? DefaultCommandTimeout;
        _logger = logger;
    }

    /// <inheritdoc />
    /// <remarks>Always <c>postgresql</c>.</remarks>
    public string Key => "postgresql";

    /// <inheritdoc />
    /// <remarks>Always <c>PostgreSQL</c>.</remarks>
    public string DisplayName => "PostgreSQL";

    /// <inheritdoc />
    /// <remarks>
    /// The tenant part (when requested) counts the tenant's usage ledger, run and session rows; a failure or timeout there returns an unavailable card with a
    /// fixed note. The host part (when requested) reads the database size and the largest relations; a failure there yields a partial card with a fixed note
    /// and keeps the tenant figures. The driver's error text is logged, never returned.
    /// </remarks>
    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        IReadOnlyList<TenantDatasetFigures> datasets = [];
        try
        {
            if (context.IncludeTenant)
            {
                datasets = await WithTimeoutAsync(token => ReadTenantAsync(context, token), cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning(exception, "The PostgreSQL statistics could not be read.");
            var timedOut = exception is TimeoutException or OperationCanceledException;
            return StorageSourceStatistics.Without(
                Key, DisplayName, StorageSourceState.Unavailable,
                timedOut ? StorageTenantActivity.TimedOutNote : StorageTenantActivity.CouldNotReadNote,
                StatusSeverity.Red, clock.ElapsedMilliseconds);
        }

        var totals = StorageTenantActivity.Metrics(datasets).ToList();
        var tables = context.IncludeTenant
            ? StorageTenantActivity.Tables(datasets, DateOnly.FromDateTime(context.Now.UtcDateTime)).ToList()
            : [];
        var state = StorageSourceState.Ok;
        var severity = StatusSeverity.Ok;
        string? note = null;
        if (context.IncludeHost)
        {
            try
            {
                var (hostTotals, hostTable) = await WithTimeoutAsync(ReadHostAsync, cancellationToken);
                totals.AddRange(hostTotals);
                tables.Add(hostTable);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(exception, "The PostgreSQL host statistics could not be read.");
                state = StorageSourceState.Partial;
                severity = StatusSeverity.Amber;
                note = StorageTenantActivity.HostPartFailedNote;
            }
        }

        return new StorageSourceStatistics(Key, DisplayName, state, severity, totals, null, tables, note, clock.ElapsedMilliseconds);
    }

    private async Task<IReadOnlyList<TenantDatasetFigures>> ReadTenantAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(context.Now.UtcDateTime);
        var since = new DateTimeOffset(StorageTenantActivity.WindowStart(today).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var untilExclusive = new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        var embeddings = await FiguresAsync(connection, "lari_embedding_usage", "recorded_at", StorageTenantActivity.LedgerKey, context.TenantId, since, untilExclusive, cancellationToken);
        var generations = await FiguresAsync(connection, "lari_generation_usage", "recorded_at", StorageTenantActivity.LedgerKey, context.TenantId, since, untilExclusive, cancellationToken);
        var runs = await FiguresAsync(connection, "lari_agent_runs", "created_at", StorageTenantActivity.RunsKey, context.TenantId, since, untilExclusive, cancellationToken);
        var sessions = await FiguresAsync(connection, "lari_chat_sessions", "created_at", StorageTenantActivity.SessionsKey, context.TenantId, since, untilExclusive, cancellationToken);
        return [Merge(embeddings, generations), runs, sessions];
    }

    /// <summary>
    /// The figures of one table. The table and column names are constants of this class, never caller input, so they are written into the
    /// statement; the tenant and the window are parameters.
    /// </summary>
    private async Task<TenantDatasetFigures> FiguresAsync(
        NpgsqlConnection connection,
        string table,
        string timeColumn,
        string key,
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken)
    {
        var label = StorageTenantActivity.LabelOf(key);
        if (!await TableExistsAsync(connection, table, cancellationToken))
        {
            return new TenantDatasetFigures(key, label, 0, null, new Dictionary<DateOnly, long>());
        }

        long rows;
        DateTimeOffset? oldest = null;
        await using (var command = Command(connection, $"SELECT count(*), min({timeColumn}) FROM {table} WHERE tenant_id = @tenant"))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            rows = reader.GetInt64(0);
            if (!reader.IsDBNull(1))
            {
                oldest = new DateTimeOffset(reader.GetDateTime(1).ToUniversalTime(), TimeSpan.Zero);
            }
        }

        var perDay = new Dictionary<DateOnly, long>();
        await using (var command = Command(
            connection,
            $"SELECT ({timeColumn} AT TIME ZONE 'UTC')::date AS day, count(*) FROM {table} "
            + $"WHERE tenant_id = @tenant AND {timeColumn} >= @from AND {timeColumn} < @to GROUP BY 1"))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("from", since.UtcDateTime);
            command.Parameters.AddWithValue("to", untilExclusive.UtcDateTime);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                perDay[reader.GetFieldValue<DateOnly>(0)] = reader.GetInt64(1);
            }
        }

        return new TenantDatasetFigures(key, label, rows, oldest, perDay);
    }

    private async Task<bool> TableExistsAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, "SELECT to_regclass(@name) IS NOT NULL");
        command.Parameters.AddWithValue("name", table);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<(IReadOnlyList<StorageMetric> Totals, StorageTable Table)> ReadHostAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        long databaseSize;
        await using (var command = Command(connection, "SELECT pg_database_size(current_database())"))
        {
            databaseSize = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        }

        long tableCount;
        await using (var command = Command(connection, "SELECT count(*) FROM pg_stat_user_tables"))
        {
            tableCount = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        await using (var command = Command(
            connection,
            """
            SELECT s.relname, s.n_live_tup, pg_relation_size(s.relid), pg_total_relation_size(s.relid), pg_indexes_size(s.relid)
            FROM pg_stat_user_tables s
            ORDER BY pg_total_relation_size(s.relid) DESC, s.relname
            LIMIT @limit
            """))
        {
            command.Parameters.AddWithValue("limit", LargestRelations);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["table"] = reader.GetString(0),
                    ["rows"] = reader.GetInt64(1),
                    ["size"] = reader.GetInt64(2),
                    ["totalSize"] = reader.GetInt64(3),
                    ["indexSize"] = reader.GetInt64(4)
                });
            }
        }

        IReadOnlyList<StorageMetric> totals =
        [
            new StorageMetric("databaseSize", "Database size", databaseSize, StorageUnit.Bytes, StatusScope.Host),
            new StorageMetric("tables", "Tables", tableCount, StorageUnit.Count, StatusScope.Host)
        ];
        var table = new StorageTable(
            "largestRelations", $"Largest tables (top {LargestRelations})",
            [
                new StorageColumn("table", "Table", null),
                new StorageColumn("rows", "Rows (estimate)", StorageUnit.Count),
                new StorageColumn("size", "Data size", StorageUnit.Bytes),
                new StorageColumn("totalSize", "Total size", StorageUnit.Bytes),
                new StorageColumn("indexSize", "Index size", StorageUnit.Bytes)
            ],
            rows, Truncated: false, StatusScope.Host);
        return (totals, table);
    }

    private NpgsqlCommand Command(NpgsqlConnection connection, string sql)
        => new(sql, connection) { CommandTimeout = Math.Max(1, (int)Math.Ceiling(_commandTimeout.TotalSeconds)) };

    private async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_commandTimeout);
        return await work(cts.Token).WaitAsync(_commandTimeout, cancellationToken);
    }

    private static TenantDatasetFigures Merge(TenantDatasetFigures first, TenantDatasetFigures second)
    {
        var perDay = new Dictionary<DateOnly, long>(first.PerDay);
        foreach (var (day, count) in second.PerDay)
        {
            perDay[day] = perDay.GetValueOrDefault(day) + count;
        }

        var oldest = (first.Oldest, second.Oldest) switch
        {
            (null, var other) => other,
            (var one, null) => one,
            var (one, other) => one < other ? one : other
        };
        return first with { Rows = first.Rows + second.Rows, Oldest = oldest, PerDay = perDay };
    }
}
