using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// The contract of <see cref="IUsageRollupStore"/>, run against every implementation: a replace is atomic under a concurrent reader,
/// a re-replace clears the dirty flag, marking an unknown day is ignored, a day with another schema version is not clean, tenants
/// are isolated, and the tenant state round-trips.
/// </summary>
public static class UsageRollupStoreContract
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateOnly Day = new(2026, 3, 10);
    private static readonly DateTimeOffset RolledAt = new(2026, 3, 11, 1, 2, 3, TimeSpan.Zero);

    public static UsageRollupRow Row(string tenant, DateOnly day, int index, long calls = 1)
        => new(
            tenant, day, index % 3 == 0 ? UsageRollupKind.Generation : UsageRollupKind.Ledger,
            UserId: index % 2 == 0 ? "u" + index : string.Empty, AgentId: "a" + (index % 4), Provider: "anthropic", Model: "m" + index,
            Purpose: index % 3 == 0 ? UsageRollupRow.NoPurpose : (int)EmbeddingUsagePurpose.ChatCompletion,
            Executor: index % 5 == 0 ? "claude-code" : string.Empty, Operation: index % 3 == 0 ? "image:per_image" : string.Empty,
            Currency: "USD",
            new UsageMeasures(
                Calls: calls, Tokens: 100 + index, InputTokens: 60, OutputTokens: 40, CacheReadTokens: 7, CacheWriteTokens: 5,
                CacheWrite1hTokens: 3, ReasoningTokens: 2, Cost: 0.1234567891m * (index + 1), UnpricedCalls: 1, UnavailableCalls: 1,
                EstimatedCalls: 1, PartialCalls: 1, Sessions: 4, Units: 2.5m))
        {
            AgentName = index % 2 == 0 ? "Agent " + (index % 4) : string.Empty
        };

    private static UsageRollupDay MakeDay(string tenant, DateOnly day, int rows, int schemaVersion = UsageRollupSchema.Current, long ledgerRows = 11)
        => new(tenant, day, schemaVersion, ledgerRows, 3, RolledAt, Enumerable.Range(0, rows).Select(index => Row(tenant, day, index)).ToArray());

    private static string Fingerprint(IEnumerable<UsageRollupRow> rows) => string.Join("\n", UsageRollupFold.Ordered(rows).Select(row => row.ToString()));

    public static async Task RowsRoundTripFieldByFieldAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        var written = MakeDay(tenant, Day, 12);
        await store.ReplaceDayAsync(written, Ct);

        var rows = await store.ListRowsAsync(tenant, [Day], Ct);
        Assert.Equal(Fingerprint(written.Rows), Fingerprint(rows));
        var state = Assert.Single(await store.ListDayStatesAsync(tenant, Day, Day, Ct));
        Assert.Equal(Day, state.Day);
        Assert.Equal(UsageRollupSchema.Current, state.SchemaVersion);
        Assert.Equal(11, state.LedgerRows);
        Assert.Equal(3, state.GenerationRows);
        Assert.False(state.Dirty);
        Assert.True(state.IsClean);
        Assert.True((state.RolledAt - RolledAt).Duration() < TimeSpan.FromSeconds(1));
    }

    public static async Task SumsMatchTheFoldOfTheRowsAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        var first = MakeDay(tenant, Day, 30);
        var second = MakeDay(tenant, Day.AddDays(1), 17);
        await store.ReplaceDayAsync(first, Ct);
        await store.ReplaceDayAsync(second, Ct);

        static string Print(IEnumerable<UsageRollupSum> sums)
            => string.Join("\n", sums.Select(sum => (sum with { Cost = sum.Cost / 1.0000000000000000000000000000m }).ToString()).Order(StringComparer.Ordinal));

        var expected = UsageRollupSum.Fold(first.Rows.Concat(second.Rows));
        Assert.Equal(Print(expected), Print(await store.SumRowsAsync(tenant, [Day, Day.AddDays(1), Day.AddDays(2)], Ct)));
        Assert.Empty(await store.SumRowsAsync(tenant, [], Ct));
    }

    /// <summary>The report built from the merged view equals the one built row by row, so nothing is lost or counted twice.</summary>
    public static async Task MergedRowsGiveTheSameReportAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        var days = new[] { Day, Day.AddDays(1), Day.AddDays(2) };
        foreach (var (day, offset) in days.Select((value, position) => (value, position)))
        {
            var rows = Enumerable.Range(0, 60).Select(index =>
            {
                var row = Row(tenant, day, index);
                // The same dimensions on every day, so days merge; priced, partly priced and unpriced calls; a name that changes.
                var unpriced = (index + offset) % 3;
                return row with
                {
                    UserId = "u" + (index % 2),
                    Model = "m" + (index % 3),
                    Purpose = index % 11 == 1 ? (int)EmbeddingUsagePurpose.GenerationUnpriced : row.Purpose,
                    Kind = index % 13 == 4 ? UsageRollupKind.SessionsStarted : row.Kind,
                    AgentName = offset == 2 && index % 4 == 0 ? string.Empty : "Agent " + (index % 4) + " v" + offset,
                    Measures = row.Measures with { Calls = 2, UnpricedCalls = unpriced }
                };
            }).GroupBy(row => row.Key).Select(group => group.First()).ToArray();
            await store.ReplaceDayAsync(new UsageRollupDay(tenant, day, UsageRollupSchema.Current, rows.Length, 0, RolledAt, rows), Ct);
        }

        var since = new DateTimeOffset(Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        static string Print(UsageReportAccumulator accumulator, DateTimeOffset since)
        {
            var report = accumulator.Build(since, since.AddDays(3), false, 3, 0);
            var text = JsonSerializer.Serialize(report) + string.Join(";", accumulator.AgentNames.OrderBy(pair => pair.Key, StringComparer.Ordinal));
            // A decimal keeps the scale it was added with; only the value matters.
            return Regex.Replace(text, @"(\.\d*?)0+(?=\D)", "$1").Replace(".,", ",").Replace(".}", "}");
        }

        var expected = new UsageReportAccumulator();
        expected.Add(await store.ListRowsAsync(tenant, days, Ct));
        var merged = new UsageReportAccumulator();
        merged.Add(await store.MergeRowsAsync(tenant, days, Ct));

        Assert.Equal(Print(expected, since), Print(merged, since));
        var none = await store.MergeRowsAsync(tenant, [], Ct);
        Assert.Empty(none.Totals);
        Assert.Empty(none.Daily);
    }

    public static async Task AnEmptyDayIsADayAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        await store.ReplaceDayAsync(MakeDay(tenant, Day, 0, ledgerRows: 0), Ct);
        Assert.Empty(await store.ListRowsAsync(tenant, [Day], Ct));
        Assert.Single(await store.ListDayStatesAsync(tenant, Day, Day, Ct));
    }

    public static async Task ReReplaceClearsDirtyAndSwapsTheRowsAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        await store.ReplaceDayAsync(MakeDay(tenant, Day, 5), Ct);
        await store.MarkDirtyAsync(tenant, [Day], Ct);
        Assert.True(Assert.Single(await store.ListDayStatesAsync(tenant, Day, Day, Ct)).Dirty);

        var replacement = MakeDay(tenant, Day, 2, ledgerRows: 99);
        await store.ReplaceDayAsync(replacement, Ct);

        var state = Assert.Single(await store.ListDayStatesAsync(tenant, Day, Day, Ct));
        Assert.False(state.Dirty);
        Assert.Equal(99, state.LedgerRows);
        Assert.Equal(Fingerprint(replacement.Rows), Fingerprint(await store.ListRowsAsync(tenant, [Day], Ct)));
    }

    public static async Task MarkDirtyOfAnUnknownDayIsIgnoredAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        await store.ReplaceDayAsync(MakeDay(tenant, Day, 1), Ct);
        await store.MarkDirtyAsync(tenant, [Day.AddDays(5), Day.AddDays(6)], Ct);

        var states = await store.ListDayStatesAsync(tenant, Day.AddDays(-30), Day.AddDays(30), Ct);
        var only = Assert.Single(states);
        Assert.Equal(Day, only.Day);
        Assert.False(only.Dirty);
    }

    public static async Task ASchemaVersionMismatchReadsAsNotCleanAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        await store.ReplaceDayAsync(MakeDay(tenant, Day, 1, schemaVersion: UsageRollupSchema.Current + 1), Ct);
        var state = Assert.Single(await store.ListDayStatesAsync(tenant, Day, Day, Ct));
        Assert.False(state.Dirty);
        Assert.False(state.IsClean);
    }

    public static async Task ListsHonourTheRangeAndTheTenantAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        var other = "t-" + Guid.NewGuid().ToString("N");
        foreach (var offset in new[] { 0, 1, 2, 5 }) await store.ReplaceDayAsync(MakeDay(tenant, Day.AddDays(offset), 2), Ct);
        await store.ReplaceDayAsync(MakeDay(other, Day, 3), Ct);

        var states = await store.ListDayStatesAsync(tenant, Day.AddDays(1), Day.AddDays(5), Ct);
        Assert.Equal([Day.AddDays(1), Day.AddDays(2), Day.AddDays(5)], states.Select(state => state.Day).ToArray());

        var rows = await store.ListRowsAsync(tenant, [Day, Day.AddDays(2), Day.AddDays(3)], Ct);
        Assert.Equal(4, rows.Count);
        Assert.All(rows, row => Assert.Equal(tenant, row.TenantId));
        Assert.Empty(await store.ListRowsAsync(tenant, [], Ct));

        await store.MarkDirtyAsync(tenant, [Day], Ct);
        Assert.False(Assert.Single(await store.ListDayStatesAsync(other, Day, Day, Ct)).Dirty);
        Assert.Equal(3, (await store.ListRowsAsync(other, [Day], Ct)).Count);
    }

    public static async Task TenantStateRoundTripsAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        var empty = await store.GetTenantStateAsync(tenant, Ct);
        Assert.Null(empty.LastPassAt);
        Assert.Null(empty.LastVerificationAt);
        Assert.Null(empty.RawPurgedBefore);

        var saved = new UsageRollupTenantState(tenant, RolledAt, RolledAt.AddHours(1), Day, RolledAt.AddHours(2));
        await store.SaveTenantStateAsync(saved, Ct);
        var read = await store.GetTenantStateAsync(tenant, Ct);
        Assert.True((read.LastPassAt!.Value - saved.LastPassAt!.Value).Duration() < TimeSpan.FromSeconds(1));
        Assert.True((read.LastVerificationAt!.Value - saved.LastVerificationAt!.Value).Duration() < TimeSpan.FromSeconds(1));
        Assert.Equal(Day, read.RawPurgedBefore);

        await store.SaveTenantStateAsync(saved with { LastVerificationAt = null, RawPurgedBefore = null }, Ct);
        var cleared = await store.GetTenantStateAsync(tenant, Ct);
        Assert.Null(cleared.LastVerificationAt);
        Assert.Null(cleared.RawPurgedBefore);
        Assert.NotNull(cleared.LastPassAt);
    }

    /// <summary>
    /// A reader loop never sees a partial day while a writer swaps between two days of different content: every read is wholly the
    /// first version or wholly the second.
    /// </summary>
    public static async Task ReplaceIsAtomicUnderAConcurrentReaderAsync(IUsageRollupStore store)
    {
        var tenant = "t-" + Guid.NewGuid().ToString("N");
        var first = MakeDay(tenant, Day, 40);
        var second = MakeDay(tenant, Day, 25);
        var firstPrint = Fingerprint(first.Rows);
        var secondPrint = Fingerprint(second.Rows);
        await store.ReplaceDayAsync(first, Ct);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var torn = 0;
        var reads = 0;
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var print = Fingerprint(await store.ListRowsAsync(tenant, [Day], Ct));
                Interlocked.Increment(ref reads);
                if (print != firstPrint && print != secondPrint) Interlocked.Increment(ref torn);
            }
        }, Ct);

        // Keep swapping until the reader has seen enough versions (a fast store can finish 30 swaps before the reader starts).
        var deadline = DateTime.UtcNow.AddSeconds(20);
        for (var round = 0; round < 30 || (Volatile.Read(ref reads) < 100 && DateTime.UtcNow < deadline); round++)
        {
            await store.ReplaceDayAsync(round % 2 == 0 ? second : first, Ct);
            await Task.Yield();
        }

        await stop.CancelAsync();
        await reader.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(reads > 0);
        Assert.Equal(0, torn);
    }
}
