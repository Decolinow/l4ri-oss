using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Persistence.PostgreSql.Shared;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using NpgsqlTypes;
using Testcontainers.PostgreSql;

namespace Lari.AI.Benchmarks;

/// <summary>Which database a <see cref="UsageRollupBenchmarks"/> run measures.</summary>
public enum UsageBenchmarkStore
{
    MongoDb,
    PostgreSql
}

/// <summary>
/// The performance plan of the usage rollups (spec A-01, "Performance"). One million deterministic ledger rows over 90 UTC days (about
/// 11,000 a day, 25 users, 6 agents, 8 models, 60 percent chat completions, 25 percent RAG and memory embeddings, 15 percent supporting
/// calls, 3 percent unpriced, 1 percent partial), 20,000 generation rows and 5,000 sessions are written into a Testcontainers MongoDB or
/// PostgreSQL, the 90 days are rolled, and then BenchmarkDotNet measures:
/// <list type="number">
/// <item><see cref="Report90Days_Rollups"/> against <see cref="Report90Days_Raw"/> (the store aggregation, <c>source=raw</c>);</item>
/// <item><see cref="RollOneDay_11k"/> and <see cref="RollOneDay_110k"/>: wall time, and the peak working-set growth printed at the end
/// (the job's memory must not grow with the rows);</item>
/// <item><see cref="ReferenceFold_OneDay"/>: the application fold over the same day, as the reference the aggregation replaces;</item>
/// <item><see cref="LedgerInsert_Single"/>, <see cref="LedgerInsert_16Concurrent"/> and the generation insert: the p50 and p99 columns are
/// the regression guard of the write path (the ledger index set is unchanged by the rollups, so the numbers must not move);</item>
/// <item>the index sizes, printed at the end;</item>
/// <item><see cref="Budget30Days_AllRaw"/> against <see cref="Budget30Days_RolledPlusTail"/>: the budget evaluation of a month on a
/// cache miss.</item>
/// </list>
/// Targets (12-core WSL2 machine of the operations guide): the rollup report p95 at most 150 ms and at most a tenth of the raw report; the
/// raw store aggregation over 90 days at most 5 s; rolling one day at most 1.5 s; working-set growth between the 11,000 and the 110,000-row
/// day at most 50 MB; ledger insert p99 within 5 percent of the baseline measured before the change; budget evaluation of a month at most
/// 2.5 s all raw and at most 100 ms with rolled days plus the raw tail.
/// <para>
/// Run in WSL (Docker): <c>dotnet run -c Release --project Lari/Lari.AI.Benchmarks -- --filter "*UsageRollupBenchmarks*"</c>. The environment
/// variable <c>LARI_BENCH_USAGE_ROWS</c> scales the ledger (default 1000000; a smoke run uses 90000) and <c>LARI_BENCH_USAGE_STORES</c>
/// (<c>mongodb</c>, <c>postgresql</c>) limits the databases. The numbers go into the billing guide.
/// </para>
/// </summary>
[BenchmarkCategory("Infra")]
[MemoryDiagnoser]
[Config(typeof(UsageBenchmarkConfig))]
public class UsageRollupBenchmarks : IAsyncDisposable
{
    private const string Tenant = "bench-tenant";
    private const int Days = 90;
    private const int BigDayRows = 110_000;
    private const int GenerationRowCount = 20_000;
    private const int SessionCount = 5_000;

    private sealed class UsageBenchmarkConfig : ManualConfig
    {
        public UsageBenchmarkConfig()
        {
            // Setup is minutes long and the measured operations are seconds to milliseconds: monitoring runs each iteration once, with no pilot.
            AddJob(Job.Default.WithStrategy(RunStrategy.Monitoring).WithLaunchCount(1).WithWarmupCount(1).WithIterationCount(7));
            AddColumn(new PercentileColumn(50), new PercentileColumn(95), new PercentileColumn(99));
        }
    }

    /// <summary>A percentile of the measured iterations in milliseconds (BenchmarkDotNet ships no p99 column).</summary>
    private sealed class PercentileColumn(int percentile) : IColumn
    {
        public string Id => $"P{percentile}ms";
        public string ColumnName => $"P{percentile} [ms]";
        public bool AlwaysShow => true;
        public ColumnCategory Category => ColumnCategory.Statistics;
        public int PriorityInCategory => percentile;
        public bool IsNumeric => true;
        public UnitType UnitType => UnitType.Time;
        public string Legend => $"The {percentile}th percentile of the measured iterations, in milliseconds";
        public bool IsAvailable(Summary summary) => true;
        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;
        public string GetValue(Summary summary, BenchmarkCase benchmarkCase)
            => summary[benchmarkCase]?.ResultStatistics is { } statistics
                ? (statistics.Percentiles.Percentile(percentile) / 1_000_000.0).ToString("F2", CultureInfo.InvariantCulture)
                : "NA";
        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style) => GetValue(summary, benchmarkCase);
    }

    private static readonly string[] Users = Enumerable.Range(0, 25).Select(index => $"user-{index:00}").ToArray();
    private static readonly string[] Agents = Enumerable.Range(0, 6).Select(index => Guid.Parse($"00000000-0000-0000-0000-{index + 1:000000000000}").ToString()).ToArray();
    private static readonly string[] Models = Enumerable.Range(0, 8).Select(index => $"model-{index}").ToArray();

    private ContainerFixture? _mongoFixture;
    private PostgreSqlContainer? _postgres;
    private NpgsqlDataSource? _dataSource;
    private IMongoDatabase? _mongoDatabase;
    private IEmbeddingUsageStore _ledger = null!;
    private IGenerationUsageStore _generation = null!;
    private IChatSessionStore _sessions = null!;
    private IUsageRollupStore _rollups = null!;
    private UsageRollupBuilder _builder = null!;
    private UsageAnalyticsService _analytics = null!;
    private BudgetService _budgetAllRaw = null!;
    private BudgetService _budgetRolled = null!;
    private DateOnly _firstDay;
    private DateOnly _midDay;
    private DateOnly _bigDay;
    private DateTimeOffset _since;
    private DateTimeOffset _until;
    private readonly List<string> _notes = [];
    private bool _disposed;

    /// <summary>The ledger size; <c>LARI_BENCH_USAGE_ROWS</c> overrides the default of one million.</summary>
    [Params(1_000_000)]
    public int LedgerRows { get; set; }

    [ParamsSource(nameof(Stores))]
    public UsageBenchmarkStore Store { get; set; }

    public static IEnumerable<UsageBenchmarkStore> Stores()
    {
        var only = Environment.GetEnvironmentVariable("LARI_BENCH_USAGE_STORES");
        foreach (var store in Enum.GetValues<UsageBenchmarkStore>())
        {
            if (string.IsNullOrWhiteSpace(only) || only.Contains(store.ToString(), StringComparison.OrdinalIgnoreCase)) yield return store;
        }
    }

    [GlobalSetup]
    public async Task Setup()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("LARI_BENCH_USAGE_ROWS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) && rows > 0)
        {
            LedgerRows = rows;
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _firstDay = today.AddDays(-Days);
        _midDay = today.AddDays(-Days / 2);
        _bigDay = _firstDay.AddDays(-1);
        _since = UsageRollupBuilder.StartOf(_firstDay);
        _until = DateTimeOffset.UtcNow;

        if (Store == UsageBenchmarkStore.MongoDb)
        {
            _mongoFixture = new ContainerFixture();
            await _mongoFixture.StartMongoAsync();
            _mongoDatabase = _mongoFixture.GetMongoDatabase("usage-benchmark");
            var ledger = new MongoEmbeddingUsageStore(_mongoDatabase);
            var generation = new MongoGenerationUsageStore(_mongoDatabase);
            var sessions = new MongoChatSessionStore(_mongoDatabase);
            var rollups = new MongoUsageRollupStore(_mongoDatabase);
            await ledger.MigrateAsync(default);
            await generation.MigrateAsync(default);
            await sessions.MigrateAsync(default);
            await rollups.MigrateAsync(default);
            (_ledger, _generation, _sessions, _rollups) = (ledger, generation, sessions, rollups);
            await InsertLedgerMongoAsync();
        }
        else
        {
            _postgres = new PostgreSqlBuilder("postgres:17.11-alpine3.23").Build();
            await _postgres.StartAsync();
            _dataSource = PostgresCommandMetrics.CreateDataSource(_postgres.GetConnectionString());
            _ledger = new PostgresEmbeddingUsageStore(_dataSource);
            _generation = new PostgresGenerationUsageStore(_dataSource);
            _sessions = new PostgresChatSessionStore(_dataSource);
            _rollups = new PostgresUsageRollupStore(_dataSource);
            // Each store creates its tables and indexes on first use.
            _ = await _ledger.GetBoundsAsync(Tenant);
            _ = await _generation.ListPageAsync(Tenant, null, null, null, 1);
            _ = await _rollups.GetTenantStateAsync(Tenant);
            _ = await _sessions.CountCreatedAsync(Tenant, _since, _until);
            await InsertLedgerPostgresAsync();
        }

        await InsertGenerationAndSessionsAsync();

        _builder = new UsageRollupBuilder(_ledger, _generation, _sessions);
        var options = new UsageAnalyticsOptions { RollupsEnabled = true };
        _analytics = new UsageAnalyticsService(_sessions, _ledger, _generation, _rollups, options);

        // Rolling the 90 days is the first measurement: it is what the job does on a first pass over the history.
        var stopwatch = Stopwatch.StartNew();
        for (var day = _firstDay; day < today; day = day.AddDays(1))
        {
            await _rollups.ReplaceDayAsync(await _builder.BuildDayAsync(Tenant, day));
        }

        _notes.Add($"Rolled {Days} days of {LedgerRows:N0} ledger rows in {stopwatch.Elapsed.TotalSeconds:F1} s ({stopwatch.Elapsed.TotalMilliseconds / Days:F0} ms per day).");

        var budgets = new InMemoryBudgetStore();
        await budgets.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, Limit: 1_000_000m, Period: BudgetPeriod.Monthly, Currency: "USD"));
        // A zero cache lifetime makes every call a cache miss, which is the case the benchmark is about.
        _budgetAllRaw = new BudgetService(budgets, _ledger, _generation, usageCacheTtl: TimeSpan.Zero);
        _budgetRolled = new BudgetService(budgets, _ledger, _generation, usageCacheTtl: TimeSpan.Zero, rollupStore: _rollups, analyticsOptions: options);
    }

    [Benchmark(Description = "Report, 90 days, from rollups plus the raw tail")]
    public async Task<UsageAnalyticsReport> Report90Days_Rollups()
        => await _analytics.GetReportAsync(Tenant, _since, _until, default, UsageReportSource.Auto);

    [Benchmark(Description = "Report, 90 days, source=raw (store aggregation)")]
    public async Task<UsageAnalyticsReport> Report90Days_Raw()
        => await _analytics.GetReportAsync(Tenant, _since, _until, default, UsageReportSource.Raw);

    [Benchmark(Description = "Roll one day of about 11,000 rows")]
    public async Task RollOneDay_11k()
    {
        var peak = await PeakWorkingSetGrowthAsync(async () => await _rollups.ReplaceDayAsync(await _builder.BuildDayAsync(Tenant, _midDay)));
        _notes.Add($"RollOneDay_11k: peak working-set growth {peak / 1048576.0:F1} MB.");
    }

    [Benchmark(Description = "Roll one day of 110,000 rows")]
    public async Task RollOneDay_110k()
    {
        var peak = await PeakWorkingSetGrowthAsync(async () => await _rollups.ReplaceDayAsync(await _builder.BuildDayAsync(Tenant, _bigDay)));
        _notes.Add($"RollOneDay_110k: peak working-set growth {peak / 1048576.0:F1} MB.");
    }

    [Benchmark(Description = "Reference: application fold over the same day of about 11,000 rows")]
    public async Task<int> ReferenceFold_OneDay()
    {
        var from = UsageRollupBuilder.StartOf(_midDay);
        var rows = await _ledger.ListAsync(Tenant, since: from, until: from.AddDays(1).AddTicks(-1), limit: int.MaxValue);
        return UsageRollupFold.FromLedger(rows).Count;
    }

    [Benchmark(Description = "Ledger insert, one writer")]
    public async Task LedgerInsert_Single() => await _ledger.RecordAsync(NewLedgerRow(Random.Shared, DateTimeOffset.UtcNow));

    [Benchmark(Description = "Ledger insert, 16 concurrent writers (16 rows)", OperationsPerInvoke = 16)]
    public async Task LedgerInsert_16Concurrent()
        => await Parallel.ForEachAsync(Enumerable.Range(0, 16), new ParallelOptions { MaxDegreeOfParallelism = 16 },
            async (_, token) => await _ledger.RecordAsync(NewLedgerRow(Random.Shared, DateTimeOffset.UtcNow), token));

    [Benchmark(Description = "Generation insert, one writer")]
    public async Task GenerationInsert_Single()
        => await _generation.RecordAsync(NewGenerationRow(Random.Shared, DateTimeOffset.UtcNow));

    [Benchmark(Description = "Budget evaluation of a month, cache miss, all raw (SumAsync)")]
    public async Task<BudgetStatus> Budget30Days_AllRaw() => await _budgetAllRaw.GetStatusAsync(Tenant);

    [Benchmark(Description = "Budget evaluation of a month, cache miss, rolled days plus the raw tail")]
    public async Task<BudgetStatus> Budget30Days_RolledPlusTail() => await _budgetRolled.GetStatusAsync(Tenant);

    [GlobalCleanup]
    public async Task Cleanup()
    {
        foreach (var note in _notes.TakeLast(12)) Console.WriteLine($"[usage-benchmark {Store}] {note}");
        Console.WriteLine($"[usage-benchmark {Store}] {await IndexSizesAsync()}");
        await DisposeAsync();
    }

    private async Task<string> IndexSizesAsync()
    {
        if (Store == UsageBenchmarkStore.MongoDb && _mongoDatabase is not null)
        {
            var stats = await _mongoDatabase.RunCommandAsync<BsonDocument>(new BsonDocument("collStats", "lari_embedding_usage"));
            return $"lari_embedding_usage: data {stats["storageSize"].ToDouble() / 1048576:F0} MB, indexes {stats["totalIndexSize"].ToDouble() / 1048576:F0} MB.";
        }

        await using var command = _dataSource!.CreateCommand(
            "SELECT pg_table_size('lari_embedding_usage'), pg_indexes_size('lari_embedding_usage')");
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return $"lari_embedding_usage: table {reader.GetInt64(0) / 1048576.0:F0} MB, indexes {reader.GetInt64(1) / 1048576.0:F0} MB.";
    }

    /// <summary>Runs the action while a sampler records the working set every 20 ms, and returns the growth over the start of the run.</summary>
    private static async Task<long> PeakWorkingSetGrowthAsync(Func<Task> action)
    {
        GC.Collect();
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var baseline = process.WorkingSet64;
        var peak = baseline;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                process.Refresh();
                peak = Math.Max(peak, process.WorkingSet64);
                try { await Task.Delay(20, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        await action();
        await stop.CancelAsync();
        await sampler;
        return Math.Max(0, peak - baseline);
    }

    // ---- deterministic data ----

    private static EmbeddingUsageRecord NewLedgerRow(Random random, DateTimeOffset at)
    {
        var roll = random.Next(100);
        var purpose = roll < 60
            ? EmbeddingUsagePurpose.ChatCompletion
            : roll < 85
                ? new[] { EmbeddingUsagePurpose.RagIngest, EmbeddingUsagePurpose.RagSearch, EmbeddingUsagePurpose.MemoryWrite, EmbeddingUsagePurpose.MemorySearch, EmbeddingUsagePurpose.Chunking }[random.Next(5)]
                : new[] { EmbeddingUsagePurpose.QueryExpansion, EmbeddingUsagePurpose.Reranking, EmbeddingUsagePurpose.EntityExtraction, EmbeddingUsagePurpose.ContextSummarization }[random.Next(4)];
        var input = random.Next(50, 3000);
        var output = purpose == EmbeddingUsagePurpose.ChatCompletion ? random.Next(20, 1500) : 0;
        var unpriced = random.Next(100) < 3;
        return new EmbeddingUsageRecord(
            Guid.CreateVersion7(), Tenant, purpose, input + output,
            UserId: Users[random.Next(Users.Length)], AgentId: Agents[random.Next(Agents.Length)],
            ModuleName: $"provider-{random.Next(4)}", Model: Models[random.Next(Models.Length)],
            Cost: unpriced ? null : Math.Round((input + output) / 1_000_000m * 3m, 8), Currency: "USD", Timestamp: at,
            InputTokens: input, OutputTokens: output, IsPartial: random.Next(100) < 1,
            Executor: purpose == EmbeddingUsagePurpose.ChatCompletion ? "lari" : null);
    }

    private static GenerationUsageRecord NewGenerationRow(Random random, DateTimeOffset at)
    {
        var units = random.Next(1, 5);
        return new GenerationUsageRecord(
            Guid.CreateVersion7(), Tenant, new GenerationUsageLineItem("image:per_image", $"provider-{random.Next(3)}", units, 0.04m, units * 0.04m),
            UserId: Users[random.Next(Users.Length)], Timestamp: at, AgentId: Agents[random.Next(Agents.Length)], ModelId: Models[random.Next(Models.Length)]);
    }

    /// <summary>The ledger rows of every day, in batches of 10,000: 90 days of about LedgerRows / 90 rows, plus the 110,000-row day before them.</summary>
    private IEnumerable<EmbeddingUsageRecord> LedgerRowsToWrite()
    {
        var random = new Random(20261126);
        var perDay = LedgerRows / Days;
        for (var offset = -1; offset < Days; offset++)
        {
            var day = offset < 0 ? _bigDay : _firstDay.AddDays(offset);
            var count = offset < 0 ? BigDayRows : perDay;
            var start = UsageRollupBuilder.StartOf(day);
            for (var index = 0; index < count; index++)
            {
                yield return NewLedgerRow(random, start.AddMilliseconds(random.NextInt64(86_400_000)));
            }
        }
    }

    private async Task InsertLedgerMongoAsync()
    {
        var collection = _mongoDatabase!.GetCollection<EmbeddingUsageRecord>("lari_embedding_usage");
        foreach (var batch in LedgerRowsToWrite().Chunk(10_000))
        {
            await collection.InsertManyAsync(batch, new InsertManyOptions { IsOrdered = false });
        }
    }

    private async Task InsertLedgerPostgresAsync()
    {
        foreach (var batch in LedgerRowsToWrite().Chunk(10_000))
        {
            await using var command = _dataSource!.CreateCommand(
                "INSERT INTO lari_embedding_usage (id, tenant_id, user_id, agent_id, recorded_at, data) "
                + "SELECT * FROM unnest(@ids, @tenants, @users, @agents, @ats, @data)");
            command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(row => row.Id).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("tenants", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(row => row.TenantId).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("users", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(row => row.UserId).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("agents", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(row => row.AgentId).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("ats", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = batch.Select(row => row.Timestamp.UtcDateTime).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("data", NpgsqlDbType.Array | NpgsqlDbType.Jsonb) { Value = batch.Select(row => JsonSerializer.Serialize(row)).ToArray() });
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task InsertGenerationAndSessionsAsync()
    {
        var random = new Random(20261127);
        var perDay = GenerationRowCount / Days;
        var rows = Enumerable.Range(0, Days)
            .SelectMany(offset => Enumerable.Range(0, perDay)
                .Select(_ => NewGenerationRow(random, UsageRollupBuilder.StartOf(_firstDay.AddDays(offset)).AddMilliseconds(random.NextInt64(86_400_000)))))
            .ToArray();
        await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (row, token) => await _generation.RecordAsync(row, token));

        var sessionRandom = new Random(20261128);
        var sessions = Enumerable.Range(0, SessionCount).Select(_ => new ChatSession(
            Guid.CreateVersion7(), Tenant, UsageRollupBuilder.StartOf(_firstDay.AddDays(sessionRandom.Next(Days))).AddMilliseconds(sessionRandom.NextInt64(86_400_000)),
            Users[sessionRandom.Next(Users.Length)])
        {
            DefaultAgentId = new AgentId(Guid.Parse(Agents[sessionRandom.Next(Agents.Length)]))
        }).ToArray();
        await Parallel.ForEachAsync(sessions, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (session, token) => await _sessions.UpsertAsync(session, token));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mongoFixture is not null) await _mongoFixture.DisposeAsync();
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        if (_postgres is not null) await _postgres.DisposeAsync();
    }
}
