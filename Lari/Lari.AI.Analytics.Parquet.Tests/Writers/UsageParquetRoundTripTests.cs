using System.Text;
using Lari.AI.Analytics.Parquet.Keys;
using Lari.AI.Analytics.Parquet.Schemas;
using Lari.AI.Analytics.Parquet.Writers;
using Lari.AI.Core.Billing.Domain;
using Xunit;
using ParquetType = Parquet.Meta.Type;
using ConvertedType = Parquet.Meta.ConvertedType;
using Repetition = Parquet.Meta.FieldRepetitionType;

namespace Lari.AI.Analytics.Parquet.Tests.Writers;

/// <summary>
/// Writes a seeded set per dataset and reads every column back with Parquet.Net: nulls, decimals of 12 digits, microsecond timestamps,
/// several row groups and parts, the physical and logical types the schema table promises, and the file metadata. No raw user id may
/// reach a file.
/// </summary>
public sealed class UsageParquetRoundTripTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private static readonly UsageUserKey Key = new(Secret);
    private static readonly DateTimeOffset Base = new(2026, 11, 25, 10, 20, 30, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> Metadata(string dataset) => new()
    {
        [UsageParquetSchema.MetadataSchemaVersion] = "1",
        [UsageParquetSchema.MetadataDataset] = dataset,
        [UsageParquetSchema.MetadataTenantId] = "t1",
        [UsageParquetSchema.MetadataDay] = "2026-11-25",
        [UsageParquetSchema.MetadataExportedAt] = "2026-11-26T02:30:00Z",
        [UsageParquetSchema.MetadataUserKeyAlgorithm] = UsageParquetSchema.UserKeyAlgorithm,
    };

    private static async Task<(byte[] Bytes, WrittenParquetFile File)> WriteAsync<TRow>(
        ParquetDatasetSchema<TRow> schema, IReadOnlyList<TRow> rows, string compression = "snappy", int rowGroupSize = 3, int maxRows = 1000)
    {
        await using var cursor = new RowCursor<TRow>(ToAsync(rows));
        using var stream = new MemoryStream();
        var file = await new ParquetDatasetWriter(compression, rowGroupSize)
            .WriteAsync(stream, schema, cursor, maxRows, Metadata(UsageParquetSchema.DatasetName(schema.Dataset)), Ct);
        return (stream.ToArray(), file);
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }

        await Task.CompletedTask;
    }

    private static List<EmbeddingUsageRecord> LedgerRows()
    {
        var rows = new List<EmbeddingUsageRecord>();
        for (var i = 0; i < 7; i++)
        {
            var full = i % 2 == 0;
            rows.Add(new EmbeddingUsageRecord(
                Guid.Parse($"00000000-0000-0000-0000-00000000000{i}"), "t1", i % 3 == 0 ? EmbeddingUsagePurpose.ChatCompletion : EmbeddingUsagePurpose.RagIngest,
                Tokens: 1000 + i,
                UserId: full ? "alice@example.com" : null,
                SessionId: full ? "session-" + i : null,
                RunId: full ? "run-" + i : null,
                AgentId: "agent-" + i,
                ModuleName: "anthropic",
                Model: full ? "claude-x" : null,
                Cost: i switch { 0 => 0.123456789012m, 1 => null, 2 => 1m, 3 => 1.5m, 4 => -2.25m, 5 => 0.1234567890125m, _ => 12345678901234.123456789012m },
                Currency: full ? "USD" : null,
                Timestamp: Base.AddTicks(i * 12_345_678L + 7), // sub-microsecond ticks must be truncated
                Collection: full ? "kb" : null,
                InputTokens: full ? 600 + i : null, OutputTokens: full ? 400 : null, CacheReadTokens: full ? 7 : null,
                CacheWriteTokens: full ? 5 : null, UsageUnavailable: i == 3, IsPartial: i == 4, IsEstimated: i == 5,
                ReasoningTokens: full ? 2 : null, CacheWrite1hTokens: full ? 1 : null, Executor: full ? "claude-code" : null,
                RootRunId: full ? "root-" + i : null, RepricedAt: i == 2 ? Base.AddDays(1).AddTicks(3) : null,
                ServiceTier: full ? "priority" : null));
        }

        return rows;
    }

    private static DateTime Micros(DateTimeOffset value) => new(value.UtcDateTime.Ticks - value.UtcDateTime.Ticks % 10, DateTimeKind.Utc);

    [Fact]
    public async Task TheLedgerDatasetRoundTripsEveryColumn_AcrossRowGroups()
    {
        var rows = LedgerRows();
        var (bytes, written) = await WriteAsync(LedgerRowWriter.Create(Key), rows);

        var read = await ParquetFileReader.ReadAsync(bytes, Ct);

        Assert.Equal(7, written.RowCount());
        Assert.Equal(7, read.RowCount);
        Assert.Equal(3, read.RowGroups); // 3 + 3 + 1 rows
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            Assert.Equal("t1", read["tenant_id", i]);
            Assert.Equal(r.Id.ToString("D"), read["id", i]);
            Assert.Equal(Micros(r.Timestamp), read["timestamp", i]);
            Assert.Equal(r.Purpose.ToString(), read["purpose", i]);
            Assert.Equal(Key.Compute("t1", r.UserId), read["user_key", i]);
            Assert.Equal(r.SessionId, read["session_id", i]);
            Assert.Equal(r.RunId, read["run_id", i]);
            Assert.Equal(r.RootRunId, read["root_run_id", i]);
            Assert.Equal(r.AgentId, read["agent_id", i]);
            Assert.Equal(r.ModuleName, read["provider", i]);
            Assert.Equal(r.Executor, read["executor", i]);
            Assert.Equal(r.Model, read["model", i]);
            Assert.Equal(r.Collection, read["collection", i]);
            Assert.Equal((long)r.Tokens, read["tokens", i]);
            Assert.Equal((long?)r.InputTokens, read["input_tokens", i]);
            Assert.Equal((long?)r.OutputTokens, read["output_tokens", i]);
            Assert.Equal((long?)r.CacheReadTokens, read["cache_read_tokens", i]);
            Assert.Equal((long?)r.CacheWriteTokens, read["cache_write_tokens", i]);
            Assert.Equal((long?)r.CacheWrite1hTokens, read["cache_write_1h_tokens", i]);
            Assert.Equal((long?)r.ReasoningTokens, read["reasoning_tokens", i]);
            Assert.Equal(r.Cost is { } cost ? Math.Round(cost, 12, MidpointRounding.ToEven) : (decimal?)null, read["cost", i]);
            Assert.Equal(r.Currency, read["currency", i]);
            Assert.Equal(r.RepricedAt is { } at ? Micros(at) : (DateTime?)null, read["repriced_at", i]);
            Assert.Equal(r.IsEstimated, read["is_estimated", i]);
            Assert.Equal(r.IsPartial, read["is_partial", i]);
            Assert.Equal(r.UsageUnavailable, read["usage_unavailable", i]);
            Assert.Equal(r.ServiceTier, read["service_tier", i]);
        }
    }

    [Fact]
    public async Task Decimals_AreRoundedHalfEvenToTwelveDigits_AndTimestampsAreTruncatedToMicroseconds()
    {
        var rows = LedgerRows();
        var (bytes, _) = await WriteAsync(LedgerRowWriter.Create(Key), rows);

        var read = await ParquetFileReader.ReadAsync(bytes, Ct);

        Assert.Equal(0.123456789012m, read["cost", 0]);
        Assert.Null(read["cost", 1]);
        Assert.Equal(1m, read["cost", 2]);
        Assert.Equal(1.5m, read["cost", 3]);
        Assert.Equal(-2.25m, read["cost", 4]);
        Assert.Equal(0.123456789012m, read["cost", 5]); // ...0125 rounds half-even to ...012
        Assert.Equal(12345678901234.123456789012m, read["cost", 6]);
        // Row 0 carries 7 extra ticks (700 ns) that must not reach the file: 12345678 ticks = 1.2345678 s is not a multiple of 10 either.
        var timestamp = (DateTime)read["timestamp", 1]!;
        Assert.Equal(DateTimeKind.Utc, timestamp.Kind);
        Assert.Equal(0, timestamp.Ticks % 10);
        Assert.Equal(Base.UtcDateTime.Ticks + 12_345_678L + 7 - (12_345_678L + 7 + Base.UtcDateTime.Ticks) % 10, timestamp.Ticks);
    }

    [Fact]
    public async Task TheSchemaCarriesTheTypesOfTheSpecTable()
    {
        var (bytes, _) = await WriteAsync(LedgerRowWriter.Create(Key), LedgerRows());
        var read = await ParquetFileReader.ReadAsync(bytes, Ct);
        var elements = read.Footer.Schema.Where(element => element.Name != "root" && element.Name != "schema").ToDictionary(element => element.Name);

        Assert.Equal((ParquetType.BYTE_ARRAY, Repetition.REQUIRED), (elements["id"].Type, elements["id"].RepetitionType));
        Assert.Equal(ConvertedType.UTF8, elements["id"].ConvertedType);
        Assert.Equal(Repetition.OPTIONAL, elements["user_key"].RepetitionType);
        Assert.Equal((ParquetType.INT64, Repetition.REQUIRED), (elements["tokens"].Type, elements["tokens"].RepetitionType));
        Assert.Equal((ParquetType.INT64, Repetition.OPTIONAL), (elements["input_tokens"].Type, elements["input_tokens"].RepetitionType));
        Assert.Equal(ParquetType.BOOLEAN, elements["is_partial"].Type);

        var timestamp = elements["timestamp"];
        Assert.Equal(ParquetType.INT64, timestamp.Type);
        // DateTimeFormat.Timestamp writes the logical type only; DateAndTimeMicros would write the legacy converted type only and
        // `DateAndTime` with a Micros unit silently writes milliseconds (see the spike notes).
        Assert.NotNull(timestamp.LogicalType?.TIMESTAMP);
        Assert.True(timestamp.LogicalType!.TIMESTAMP!.IsAdjustedToUTC);
        Assert.NotNull(timestamp.LogicalType.TIMESTAMP.Unit.MICROS);
        Assert.Equal(Repetition.REQUIRED, timestamp.RepetitionType);
        Assert.Equal(Repetition.OPTIONAL, elements["repriced_at"].RepetitionType);

        var cost = elements["cost"];
        Assert.Equal(ConvertedType.DECIMAL, cost.ConvertedType);
        Assert.Equal(12, cost.Scale);
        Assert.Equal(38, cost.Precision);
        Assert.Equal(Repetition.OPTIONAL, cost.RepetitionType);
        Assert.NotNull(cost.LogicalType?.DECIMAL);
    }

    [Fact]
    public async Task TheRollupDayIsAnInt32Date_AndTheSchemaVersionAnInt32()
    {
        var (bytes, _) = await WriteAsync(RollupRowWriter.Create(Key), [RollupRow()]);
        var read = await ParquetFileReader.ReadAsync(bytes, Ct);
        var elements = read.Footer.Schema.ToDictionary(element => element.Name);

        Assert.Equal((ParquetType.INT32, ConvertedType.DATE), (elements["day"].Type, elements["day"].ConvertedType));
        Assert.Equal(ParquetType.INT32, elements["schema_version"].Type);
        Assert.Equal(new DateOnly(2026, 11, 25), read["day", 0]);
    }

    [Fact]
    public async Task TheFileMetadataHoldsTheLayoutKeys_AndTheRowCountOfThePart()
    {
        var (bytes, _) = await WriteAsync(LedgerRowWriter.Create(Key), LedgerRows(), maxRows: 5);
        var read = await ParquetFileReader.ReadAsync(bytes, Ct);

        Assert.Equal("1", read.Metadata[UsageParquetSchema.MetadataSchemaVersion]);
        Assert.Equal("ledger", read.Metadata[UsageParquetSchema.MetadataDataset]);
        Assert.Equal("t1", read.Metadata[UsageParquetSchema.MetadataTenantId]);
        Assert.Equal("2026-11-25", read.Metadata[UsageParquetSchema.MetadataDay]);
        Assert.Equal("2026-11-26T02:30:00Z", read.Metadata[UsageParquetSchema.MetadataExportedAt]);
        Assert.Equal("hmac-sha256-hex", read.Metadata[UsageParquetSchema.MetadataUserKeyAlgorithm]);
        Assert.Equal("5", read.Metadata[UsageParquetSchema.MetadataRowCount]);
        Assert.Equal(7, new[] { "schema_version", "dataset", "tenant_id", "day", "exported_at", "row_count", "user_key_algorithm" }.Length);
    }

    [Fact]
    public async Task AFileTakesAtMostMaxRowsAndTheCursorKeepsTheRest()
    {
        var rows = LedgerRows();
        await using var cursor = new RowCursor<EmbeddingUsageRecord>(ToAsync(rows));
        var schema = LedgerRowWriter.Create(Key);
        var writer = new ParquetDatasetWriter("snappy", 2);

        var parts = new List<(WrittenParquetFile File, ParquetFileReader Read)>();
        while (await cursor.HasNextAsync())
        {
            using var stream = new MemoryStream();
            var file = await writer.WriteAsync(stream, schema, cursor, 3, Metadata("ledger"), Ct);
            parts.Add((file, await ParquetFileReader.ReadAsync(stream.ToArray(), Ct)));
        }

        Assert.Equal([3L, 3L, 1L], parts.Select(part => part.File.Rows).ToArray());
        var ids = parts.SelectMany(part => part.Read.Data["id"]).Cast<string>().ToArray();
        Assert.Equal(rows.Select(row => row.Id.ToString("D")).ToArray(), ids); // order kept, no row lost or repeated
        Assert.Equal(Micros(rows[0].Timestamp), Micros(parts[0].File.MinTimestamp!.Value));
        Assert.Equal(Micros(rows[2].Timestamp), Micros(parts[0].File.MaxTimestamp!.Value));
    }

    [Fact]
    public async Task ZstdRoundTripsLikeSnappy()
    {
        var rows = LedgerRows();
        var (snappy, _) = await WriteAsync(LedgerRowWriter.Create(Key), rows, "snappy");
        var (zstd, _) = await WriteAsync(LedgerRowWriter.Create(Key), rows, "zstd");

        var a = await ParquetFileReader.ReadAsync(snappy, Ct);
        var b = await ParquetFileReader.ReadAsync(zstd, Ct);

        foreach (var column in a.Columns)
        {
            Assert.Equal(a.Data[column], b.Data[column]);
        }
    }

    [Fact]
    public async Task TheGenerationDatasetRoundTripsEveryColumn()
    {
        var rows = new List<GenerationUsageRecord>
        {
            new(Guid.Parse("10000000-0000-0000-0000-000000000001"), "t1",
                new GenerationUsageLineItem("image:per_image", "fal", 2.5m, 0.04m, 0.1m, "USD"),
                UserId: "bob", SessionId: "s1", Timestamp: Base.AddTicks(15), AgentId: "a1", ModelId: "flux", RunId: "r1"),
            new(Guid.Parse("10000000-0000-0000-0000-000000000002"), "t1",
                new GenerationUsageLineItem("speech", "elevenlabs", 0.000000000001m, 0.123456789012m, 0m, "EUR"),
                Timestamp: Base.AddSeconds(1)),
            new(Guid.Parse("10000000-0000-0000-0000-000000000003"), "t1",
                new GenerationUsageLineItem("video:per_second:hd", "runway", 5m, 0.05m, 0.25m, ""),
                Timestamp: Base.AddSeconds(2)),
            GenerationUsageRecord.ForUnpriced(
                Guid.Parse("10000000-0000-0000-0000-000000000004"), "t1", "image", "fal", "mystery", "No price is known.", timestamp: Base.AddSeconds(3)),
        };
        var (bytes, _) = await WriteAsync(GenerationRowWriter.Create(Key), rows);

        var read = await ParquetFileReader.ReadAsync(bytes, Ct);

        Assert.Equal(["image:per_image", "speech", "video:per_second:hd", "image"], read.Data["operation"].Cast<string>().ToArray());
        Assert.Equal(["image", "speech", "video", "image"], read.Data["kind"].Cast<string>().ToArray());
        Assert.Equal(["per_image", null, "per_second:hd", null], read.Data["unit"].Cast<string?>().ToArray());
        Assert.Equal(["fal", "elevenlabs", "runway", "fal"], read.Data["provider"].Cast<string>().ToArray());
        Assert.Equal(["flux", null, null, "mystery"], read.Data["model_id"].Cast<string?>().ToArray());
        Assert.Equal([2.5m, 0.000000000001m, 5m, 0m], read.Data["units"].Cast<decimal>().ToArray());
        Assert.Equal([0.04m, 0.123456789012m, 0.05m, 0m], read.Data["unit_cost"].Cast<decimal>().ToArray());
        Assert.Equal([0.1m, 0m, 0.25m, null], read.Data["total_cost"].Cast<decimal?>().ToArray()); // an unpriced call exports no cost, never zero
        Assert.Equal([false, false, false, true], read.Data["unpriced"].Cast<bool>().ToArray());
        Assert.Equal(["USD", "EUR", "USD", "USD"], read.Data["currency"].Cast<string>().ToArray()); // a blank currency is USD
        Assert.Equal([Key.Compute("t1", "bob"), null, null, null], read.Data["user_key"].Cast<string?>().ToArray());
        Assert.Equal(["s1", null, null, null], read.Data["session_id"].Cast<string?>().ToArray());
        Assert.Equal(["r1", null, null, null], read.Data["run_id"].Cast<string?>().ToArray());
        Assert.Equal(["a1", null, null, null], read.Data["agent_id"].Cast<string?>().ToArray());
        Assert.Equal(Micros(rows[0].Timestamp), read["timestamp", 0]);
    }

    private static RollupExportRow RollupRow(int index = 0, string user = "carol", string agent = "a1", int purpose = (int)EmbeddingUsagePurpose.ChatCompletion)
        => new(
            new UsageRollupRow(
                "t1", new DateOnly(2026, 11, 25), index == 1 ? UsageRollupKind.SessionsStarted : UsageRollupKind.Ledger, user, agent,
                index == 1 ? string.Empty : "anthropic", index == 1 ? string.Empty : "claude-x", index == 1 ? UsageRollupRow.NoPurpose : purpose,
                Executor: index == 1 ? string.Empty : "lari", Operation: string.Empty, Currency: index == 1 ? string.Empty : "USD",
                new UsageMeasures(
                    Calls: 3, Tokens: 3_000_000_000, InputTokens: 2, OutputTokens: 3, CacheReadTokens: 4, CacheWriteTokens: 5, CacheWrite1hTokens: 6,
                    ReasoningTokens: 7, Cost: 1.123456789012345m, UnpricedCalls: 8, UnavailableCalls: 9, EstimatedCalls: 10, PartialCalls: 11,
                    Sessions: index == 1 ? 12 : 0, Units: 0.5m)),
            new DateTimeOffset(2026, 11, 26, 1, 2, 3, TimeSpan.Zero).AddTicks(5), 1);

    [Fact]
    public async Task TheRollupDatasetRoundTripsEveryColumn_WithSentinelsAsNull()
    {
        var rows = new List<RollupExportRow> { RollupRow(0), RollupRow(1, user: string.Empty, agent: string.Empty) };
        var (bytes, written) = await WriteAsync(RollupRowWriter.Create(Key), rows);

        var read = await ParquetFileReader.ReadAsync(bytes, Ct);

        Assert.Equal((2L, null, null), (written.Rows, written.MinTimestamp, written.MaxTimestamp));
        Assert.Equal(["Ledger", "SessionsStarted"], read.Data["kind"].Cast<string>().ToArray());
        Assert.Equal([Key.Compute("t1", "carol"), null], read.Data["user_key"].Cast<string?>().ToArray());
        Assert.Equal(["a1", null], read.Data["agent_id"].Cast<string?>().ToArray());
        Assert.Equal(["anthropic", null], read.Data["provider"].Cast<string?>().ToArray());
        Assert.Equal(["claude-x", null], read.Data["model"].Cast<string?>().ToArray());
        Assert.Equal(["lari", null], read.Data["executor"].Cast<string?>().ToArray());
        Assert.Equal([null, null], read.Data["operation"].Cast<string?>().ToArray());
        Assert.Equal(["USD", null], read.Data["currency"].Cast<string?>().ToArray());
        Assert.Equal(["ChatCompletion", null], read.Data["purpose"].Cast<string?>().ToArray());
        Assert.Equal([3L, 3L], read.Data["calls"].Cast<long>().ToArray());
        Assert.Equal([3_000_000_000L, 3_000_000_000L], read.Data["tokens"].Cast<long>().ToArray());
        Assert.Equal([0L, 12L], read.Data["sessions"].Cast<long>().ToArray());
        Assert.Equal([1.123456789012m, 1.123456789012m], read.Data["cost"].Cast<decimal>().ToArray());
        Assert.Equal([0.5m, 0.5m], read.Data["units"].Cast<decimal>().ToArray());
        Assert.Equal([new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 25)], read.Data["day"].Cast<DateOnly>().ToArray());
        Assert.Equal([new DateTime(2026, 11, 26, 1, 2, 3, DateTimeKind.Utc), new DateTime(2026, 11, 26, 1, 2, 3, DateTimeKind.Utc)], read.Data["rolled_at"].Cast<DateTime>().ToArray());
        Assert.Equal([1, 1], read.Data["schema_version"].Cast<int>().ToArray());
        foreach (var column in new[] { "unpriced_calls", "unavailable_calls", "estimated_calls", "partial_calls", "input_tokens", "output_tokens", "cache_read_tokens", "cache_write_tokens", "cache_write_1h_tokens", "reasoning_tokens" })
        {
            Assert.All(read.Data[column], value => Assert.True(value is long));
        }
    }

    [Fact]
    public async Task NoRawUserIdIsWrittenToAFile_NotInTheBytesAndNotInAnyCell()
    {
        string[] rawIds = ["alice@example.com", "bob-the-user", "carol.user.42"];
        var ledger = LedgerRows().Select((row, i) => row with { UserId = rawIds[i % 3] }).ToList();
        var generation = rawIds.Select((id, i) => new GenerationUsageRecord(
            Guid.NewGuid(), "t1", new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), UserId: id, Timestamp: Base.AddSeconds(i))).ToList();
        var rollups = rawIds.Select((id, i) => RollupRow(0, user: id)).ToList();

        var files = new[]
        {
            (await WriteAsync(LedgerRowWriter.Create(Key), ledger)).Bytes,
            (await WriteAsync(GenerationRowWriter.Create(Key), generation)).Bytes,
            (await WriteAsync(RollupRowWriter.Create(Key), rollups)).Bytes,
        };

        foreach (var bytes in files)
        {
            foreach (var id in rawIds)
            {
                Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(id)) < 0, $"The raw user id '{id}' is in a file.");
            }

            var read = await ParquetFileReader.ReadAsync(bytes, Ct);
            foreach (var value in read.Data.Values.SelectMany(column => column).OfType<string>())
            {
                Assert.DoesNotContain(rawIds, id => value.Contains(id, StringComparison.Ordinal));
            }
        }

        // The key column holds the 64-character lower-case hex key.
        var key = (string)(await ParquetFileReader.ReadAsync(files[0], Ct))["user_key", 0]!;
        Assert.Matches("^[0-9a-f]{64}$", key);
    }

    [Fact]
    public async Task ARequiredStringColumnRefusesANullValue()
    {
        var bad = LedgerRows()[0] with { TenantId = null! };

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await WriteAsync(LedgerRowWriter.Create(Key), [bad]));
    }
}

internal static class WrittenParquetFileExtensions
{
    public static long RowCount(this WrittenParquetFile file) => file.Rows;
}
