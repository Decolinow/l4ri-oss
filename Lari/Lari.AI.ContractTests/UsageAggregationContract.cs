using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// The oracle contract of the store-side aggregation: whatever a store computes in the database (a MongoDB <c>$group</c>, a PostgreSQL
/// <c>GROUP BY</c>, an in-memory fold) equals <see cref="UsageRollupFold"/> over the same rows, field by field. The seed has rows that
/// are partial, unpriced, unavailable and estimated, every purpose, blank and missing dimensions, two currencies, rows one tick
/// either side of midnight UTC and exactly at it, and a big group of rows with one timestamp.
/// </summary>
public static class UsageAggregationContract
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<EmbeddingUsageRecord>> ReadAllAsync(IEmbeddingUsageStore store, string tenant, DateTimeOffset? since, DateTimeOffset? until, int pageSize)
    {
        var all = new List<EmbeddingUsageRecord>();
        UsagePageCursor? cursor = null;
        for (;;)
        {
            var page = await store.ListPageAsync(tenant, since, until, cursor, pageSize, Ct);
            Assert.True(page.Count <= pageSize);
            all.AddRange(page);
            if (page.Count < pageSize) return all;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }
    }

    /// <summary>Midnight UTC of the seed's middle day.</summary>
    public static readonly DateTimeOffset Day0 = new(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<EmbeddingUsageRecord> SeedLedger(string tenant)
    {
        var random = new Random(20261126);
        string?[] users = ["u1", "u2", " u1 ", null, "", "   "];
        string?[] agents = ["a1", "a2", null, "  "];
        string?[] models = ["m1", "m2", null, "", " m1"];
        string?[] providers = ["anthropic", "openai", null, ""];
        string?[] executors = ["lari", "claude-code", null, ""];
        string?[] currencies = ["USD", "EUR", null, "", " EUR "];
        string?[] collections = ["image", "speech", null, "  "];
        string?[] agentNames = ["Ada", " Ada ", "Zed", "ada", null, "", "   ", "Ünïcode agent"];
        var purposes = Enum.GetValues<EmbeddingUsagePurpose>();
        var rows = new List<EmbeddingUsageRecord>();

        EmbeddingUsageRecord Make(DateTimeOffset at, int index)
        {
            var priced = random.Next(10) < 7;
            int? Maybe(int max) => random.Next(3) == 0 ? null : random.Next(max);
            return new EmbeddingUsageRecord(
                Guid.NewGuid(), tenant, purposes[random.Next(purposes.Length)], random.Next(0, 5000),
                UserId: users[random.Next(users.Length)], SessionId: index % 3 == 0 ? $"s{index % 5}" : null,
                AgentId: agents[random.Next(agents.Length)], ModuleName: providers[random.Next(providers.Length)],
                Model: models[random.Next(models.Length)],
                Cost: priced ? random.Next(0, 100_000) / 10_000m : null,
                Currency: currencies[random.Next(currencies.Length)],
                Timestamp: at, Collection: collections[random.Next(collections.Length)],
                InputTokens: Maybe(4000), OutputTokens: Maybe(1000), CacheReadTokens: Maybe(3000), CacheWriteTokens: Maybe(500),
                UsageUnavailable: random.Next(10) == 0, IsPartial: random.Next(8) == 0, IsEstimated: random.Next(9) == 0,
                ReasoningTokens: Maybe(900), CacheWrite1hTokens: Maybe(200), Executor: executors[random.Next(executors.Length)],
                AgentName: agentNames[random.Next(agentNames.Length)]);
        }

        for (var i = 0; i < 400; i++)
            rows.Add(Make(Day0.AddDays(-1).AddMilliseconds(random.NextInt64(0, 4L * 24 * 3600 * 1000)), i));

        // The edges of midnight: one tick before, exactly at, one tick after.
        foreach (var edge in new[] { Day0.AddTicks(-1), Day0, Day0.AddTicks(1), Day0.AddDays(1).AddTicks(-1), Day0.AddDays(1) })
            rows.Add(Make(edge, rows.Count));

        // A big group that shares one timestamp and one dimension tuple.
        var tied = Day0.AddHours(12);
        for (var i = 0; i < 2_500; i++)
            rows.Add(new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.RagIngest, 3, UserId: "tied", Timestamp: tied, Cost: 0.0001m));
        return rows;
    }

    public static IReadOnlyList<GenerationUsageRecord> SeedGeneration(string tenant)
    {
        var random = new Random(7);
        string?[] users = ["u1", "u2", null, " "];
        string?[] agents = ["a1", null, ""];
        string?[] models = ["flux", "tts-1", null];
        string[] operations = ["image:per_image", "speech:per_1k_chars", "video:per_minute", " "];
        string[] providers = ["fal", "elevenlabs", ""];
        string[] currencies = ["USD", "EUR", ""];
        var rows = new List<GenerationUsageRecord>();
        for (var i = 0; i < 150; i++)
        {
            var units = random.Next(1, 500) / 100m;
            var unit = random.Next(1, 300) / 1000m;
            rows.Add(new GenerationUsageRecord(
                Guid.NewGuid(), tenant,
                new GenerationUsageLineItem(operations[random.Next(operations.Length)], providers[random.Next(providers.Length)], units, unit, units * unit, currencies[random.Next(currencies.Length)]),
                users[random.Next(users.Length)], null, Day0.AddDays(-1).AddMilliseconds(random.NextInt64(0, 4L * 24 * 3600 * 1000)),
                agents[random.Next(agents.Length)], models[random.Next(models.Length)]));
        }

        foreach (var edge in new[] { Day0.AddTicks(-1), Day0, Day0.AddDays(1).AddTicks(-1), Day0.AddDays(1) })
            rows.Add(new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 0.5m, 0.5m), "u1", null, edge));

        // Calls without a price: the rollup counts them as unpriced calls with no cost.
        for (var i = 0; i < 12; i++)
            rows.Add(GenerationUsageRecord.ForUnpriced(
                Guid.NewGuid(), tenant, i % 2 == 0 ? "image" : "speech", providers[i % 2], models[i % 3], "No price.", users[i % 2],
                timestamp: Day0.AddDays(-1).AddMilliseconds(random.NextInt64(0, 4L * 24 * 3600 * 1000)), agentId: agents[i % 3]));
        return rows;
    }

    /// <summary>The windows the contract checks: all days, and one that cuts days at a time of day.</summary>
    public static IEnumerable<(DateTimeOffset Since, DateTimeOffset Until)> Windows()
    {
        yield return (Day0.AddDays(-3), Day0.AddDays(4));
        yield return (Day0.AddHours(-6), Day0.AddDays(1).AddHours(7));
        yield return (Day0, Day0.AddDays(1));
        yield return (Day0.AddMilliseconds(-1), Day0.AddMilliseconds(1));
    }

    public static async Task LedgerAggregationEqualsTheFoldAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var rows = SeedLedger(tenant);
        foreach (var row in rows) await store.RecordAsync(row, Ct);
        foreach (var row in SeedLedger(other).Take(50)) await store.RecordAsync(row, Ct);

        foreach (var (since, until) in Windows())
        {
            var window = rows.Where(row => row.Timestamp >= since && row.Timestamp < until).ToArray();
            var expected = UsageRollupFold.FromLedger(window);

            var actual = await store.AggregateAsync(tenant, since, until, cancellationToken: Ct);

            Assert.False(actual.Truncated);
            Assert.Equal(expected.Count, actual.Rows.Count);
            Assert.Equal(expected, UsageRollupFold.Ordered(actual.Rows)); // field by field
            Assert.Equal(window.Length, actual.Rows.Sum(row => row.Measures.Calls));
            Assert.All(actual.Rows, row => Assert.Equal(tenant, row.TenantId));

            var expectedSums = UsageRollupFold.SumLedger(window).OrderBy(SumKey).ToArray();
            var actualSums = (await store.SumAsync(tenant, since, until, Ct)).OrderBy(SumKey).ToArray();
            Assert.Equal(expectedSums, actualSums);

            Assert.Equal(
                UsageRollupFold.CountByDay(window.Select(row => row.Timestamp)),
                await store.CountByDayAsync(tenant, since, until, Ct));
        }

        // The edges of midnight land on the right day: a window of one millisecond either side holds the row one tick before midnight (the
        // previous day) and the rows at and one tick after it (the new day). A narrower window cannot be told apart on a microsecond column.
        var edge = await store.AggregateAsync(tenant, Day0.AddMilliseconds(-1), Day0.AddMilliseconds(1), cancellationToken: Ct);
        Assert.True(edge.Rows.Where(row => row.Day == UsageRollupFold.DayOf(Day0.AddDays(-1))).Sum(row => row.Measures.Calls) >= 1);
        Assert.True(edge.Rows.Where(row => row.Day == UsageRollupFold.DayOf(Day0)).Sum(row => row.Measures.Calls) >= 2);

        // The open sum covers everything and leaves other tenants out.
        Assert.Equal(
            UsageRollupFold.SumLedger(rows).OrderBy(SumKey).ToArray(),
            (await store.SumAsync(tenant, cancellationToken: Ct)).OrderBy(SumKey).ToArray());

        var bounds = await store.GetBoundsAsync(tenant, Ct);
        Assert.Equal(rows.Min(row => row.Timestamp), bounds!.Oldest);
        Assert.Equal(rows.Max(row => row.Timestamp), bounds.Newest);
        Assert.Null(await store.GetBoundsAsync($"none-{Guid.NewGuid():N}", Ct));
    }

    /// <summary>
    /// The spend of one brand equals the fold of the rows of that brand, over every window and with open bounds: rows of another brand,
    /// without a brand or of another tenant are left out.
    /// </summary>
    public static async Task LedgerReconciliationEqualsTheFoldAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        string?[] runs = ["r1", " r1 ", "r2", null, "", "  "];
        var rows = SeedLedger(tenant)
            .Select((row, index) => row with { RunId = runs[index % runs.Length], RootRunId = index % 4 == 0 ? runs[index / 4 % runs.Length] : null })
            .ToArray();
        foreach (var row in rows) await store.RecordAsync(row, Ct);
        var from = Day0;
        var to = Day0.AddDays(1);

        var actual = await store.AggregateForReconciliationAsync(tenant, from, to, cancellationToken: Ct);

        var expected = UsageReconciliationFold.FromLedger(rows.Where(row => row.Timestamp >= from && row.Timestamp < to));
        Assert.Equal(expected, UsageReconciliationFold.Ordered(actual.Rows));
        Assert.False(actual.Truncated);
    }

    public static async Task LedgerSumByBrandEqualsTheFoldAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        string?[] brands = ["brand-a", "brand-b", null];
        var rows = SeedLedger(tenant).Select((row, index) => row with { BrandId = brands[index % brands.Length] }).ToArray();
        foreach (var row in rows) await store.RecordAsync(row, Ct);
        foreach (var row in SeedLedger(other).Take(30)) await store.RecordAsync(row with { BrandId = "brand-a" }, Ct);
        var ofBrand = rows.Where(row => row.BrandId == "brand-a").ToArray();

        foreach (var (since, until) in Windows())
        {
            var window = ofBrand.Where(row => row.Timestamp >= since && row.Timestamp < until);
            Assert.Equal(
                UsageRollupFold.SumLedger(window).OrderBy(SumKey).ToArray(),
                (await store.SumByBrandAsync(tenant, "brand-a", since, until, Ct)).OrderBy(SumKey).ToArray());
        }

        Assert.Equal(
            UsageRollupFold.SumLedger(ofBrand).OrderBy(SumKey).ToArray(),
            (await store.SumByBrandAsync(tenant, "brand-a", cancellationToken: Ct)).OrderBy(SumKey).ToArray());
        Assert.Empty(await store.SumByBrandAsync(tenant, "brand-z", cancellationToken: Ct));
    }

    /// <summary>
    /// The service tier a call was served in is stored on the row and comes back unchanged; a row without one has none. The rollups do not group by it:
    /// rows of different tiers of one agent and model are one rollup row.
    /// </summary>
    public static async Task LedgerRowsKeepTheServiceTierAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        EmbeddingUsageRecord Row(string? tier, int minute)
            => new(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 10, UserId: "u", AgentId: "a", Model: "m", Timestamp: Day0.AddMinutes(minute), Cost: 0.5m, ServiceTier: tier);

        var priority = Row("priority", 1);
        var flex = Row("flex", 2);
        var none = Row(null, 3);
        await store.RecordAsync(priority, Ct);
        await store.RecordAsync(flex, Ct);
        await store.RecordAsync(none, Ct);

        var stored = await ReadAllAsync(store, tenant, null, null, 100);
        Assert.Equal("priority", Assert.Single(stored, row => row.Id == priority.Id).ServiceTier);
        Assert.Equal("flex", Assert.Single(stored, row => row.Id == flex.Id).ServiceTier);
        Assert.Null(Assert.Single(stored, row => row.Id == none.Id).ServiceTier);

        var rows = (await store.AggregateAsync(tenant, Day0, Day0.AddDays(1), cancellationToken: Ct)).Rows;
        Assert.Equal(3, Assert.Single(rows).Measures.Calls);
    }

    /// <summary>
    /// The name an agent had when its rows were written is stored on the row and comes back from the aggregation: one rollup row per agent id and
    /// dimension tuple, whatever its names, carrying the greatest (ordinal) non-blank trimmed name; no name at all gives an empty one.
    /// </summary>
    public static async Task LedgerRowsKeepTheAgentNameAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        EmbeddingUsageRecord Row(string? agent, string? name, int minute, string? user = "u")
            => new(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 10, UserId: user, AgentId: agent, Model: "m", Timestamp: Day0.AddMinutes(minute), Cost: 0.5m, AgentName: name);

        await store.RecordAsync(Row("renamed", "Old name", 1), Ct);
        await store.RecordAsync(Row("renamed", " New name ", 2), Ct);
        await store.RecordAsync(Row("named", "Only name", 3), Ct);
        await store.RecordAsync(Row("named", null, 4), Ct);
        await store.RecordAsync(Row("named", "   ", 5), Ct);
        await store.RecordAsync(Row("nameless", null, 6), Ct);
        await store.RecordAsync(Row(null, "No agent", 7), Ct);

        // The stored row keeps the name as written.
        var stored = await ReadAllAsync(store, tenant, null, null, 100);
        Assert.Contains(stored, row => row.AgentId == "renamed" && row.AgentName == " New name ");
        Assert.Contains(stored, row => row.AgentId == "nameless" && row.AgentName is null);

        var rows = (await store.AggregateAsync(tenant, Day0, Day0.AddDays(1), cancellationToken: Ct)).Rows;
        Assert.Equal(4, rows.Count);
        Assert.Equal("Old name", Assert.Single(rows, row => row.AgentId == "renamed").AgentName); // "New name" < "Old name" in ordinal order
        var named = Assert.Single(rows, row => row.AgentId == "named");
        Assert.Equal("Only name", named.AgentName);
        Assert.Equal(3, named.Measures.Calls);
        Assert.Equal(string.Empty, Assert.Single(rows, row => row.AgentId == "nameless").AgentName);
        Assert.Equal("No agent", Assert.Single(rows, row => row.AgentId == string.Empty).AgentName);
        Assert.Equal(UsageRollupFold.Ordered(UsageRollupFold.FromLedger(stored)), UsageRollupFold.Ordered(rows));
    }

    private static string SumKey(UsageLedgerTotal total) => $"{total.UserId}|{total.AgentId}|{total.Currency}";

    public static async Task LedgerDeleteBeforeHonoursTheLimitAndTheTenantAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var rows = Enumerable.Range(0, 10)
            .Select(i => new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Day0.AddMinutes(i)))
            .ToArray();
        foreach (var row in rows) await store.RecordAsync(row, Ct);
        var foreign = new EmbeddingUsageRecord(Guid.NewGuid(), other, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Day0.AddMinutes(-5));
        await store.RecordAsync(foreign, Ct);

        // The oldest three of the rows strictly before minute 8.
        Assert.Equal(3, await store.DeleteBeforeAsync(tenant, Day0.AddMinutes(8), 3, Ct));
        var left = await ReadAllAsync(store, tenant, null, null, 100);
        Assert.Equal(rows.Skip(3).Select(row => row.Id), left.Select(row => row.Id));

        Assert.Equal(5, await store.DeleteBeforeAsync(tenant, Day0.AddMinutes(8), 100, Ct)); // minutes 3 to 7; minute 8 is not before 8
        Assert.Equal(0, await store.DeleteBeforeAsync(tenant, Day0.AddMinutes(8), 100, Ct));
        Assert.Equal(2, (await ReadAllAsync(store, tenant, null, null, 100)).Count);
        Assert.Single(await ReadAllAsync(store, other, null, null, 100));
    }

    /// <summary>A delete by id removes the listed rows of the tenant only; an unknown id, another tenant's id and an empty list delete nothing.</summary>
    public static async Task DeleteByIdsRemovesTheListedRowsOfTheTenantAsync(IEmbeddingUsageStore ledger, IGenerationUsageStore generation)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var rows = Enumerable.Range(0, 3)
            .Select(i => new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Day0.AddMinutes(i)))
            .ToArray();
        var foreign = new EmbeddingUsageRecord(Guid.NewGuid(), other, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Day0);
        foreach (var row in rows.Append(foreign)) await ledger.RecordAsync(row, Ct);

        Assert.True(ledger.SupportsDeleteByIds);
        Assert.Equal(0, await ledger.DeleteByIdsAsync(tenant, [], Ct));
        Assert.Equal(2, await ledger.DeleteByIdsAsync(tenant, [rows[0].Id, rows[2].Id, foreign.Id, Guid.NewGuid()], Ct));
        Assert.Equal(rows[1].Id, Assert.Single(await ReadAllAsync(ledger, tenant, null, null, 100)).Id);
        Assert.Single(await ReadAllAsync(ledger, other, null, null, 100));

        var kept = new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0);
        var gone = new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0);
        var theirs = new GenerationUsageRecord(Guid.NewGuid(), other, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0);
        foreach (var row in new[] { kept, gone, theirs }) await generation.RecordAsync(row, Ct);

        Assert.True(generation.SupportsDeleteByIds);
        Assert.Equal(0, await generation.DeleteByIdsAsync(tenant, [], Ct));
        Assert.Equal(1, await generation.DeleteByIdsAsync(tenant, [gone.Id, theirs.Id], Ct));
        Assert.Equal(kept.Id, Assert.Single(await generation.ListPageAsync(tenant, null, null, null, 100, Ct)).Id);
        Assert.Single(await generation.ListPageAsync(other, null, null, null, 100, Ct));
    }

    public static async Task LedgerUpdateCostsRewritesTheCostFieldsInPlaceAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var a = new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 10, Timestamp: Day0, Cost: 1m, Currency: "USD");
        var b = new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.RagIngest, 20, Timestamp: Day0.AddMinutes(1), Cost: 2m, Currency: "USD");
        var c = new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.RagIngest, 30, Timestamp: Day0.AddMinutes(2));
        var foreign = new EmbeddingUsageRecord(Guid.NewGuid(), other, EmbeddingUsagePurpose.RagIngest, 30, Timestamp: Day0, Cost: 9m);
        foreach (var row in new[] { a, b, c, foreign }) await store.RecordAsync(row, Ct);
        var repricedAt = Day0.AddDays(5);

        var changed = await store.UpdateCostsAsync(
            tenant,
            [new UsageCostUpdate(a.Id, 1.5m, "EUR"), new UsageCostUpdate(c.Id, 0.25m, "USD"), new UsageCostUpdate(foreign.Id, 0m, "USD"), new UsageCostUpdate(Guid.NewGuid(), 1m, "USD")],
            repricedAt, Ct);

        Assert.Equal(2, changed); // the unknown id and the other tenant's row are not counted
        var read = (await ReadAllAsync(store, tenant, null, null, 100)).ToDictionary(row => row.Id);
        Assert.Equal((1.5m, "EUR", (DateTimeOffset?)repricedAt), (read[a.Id].Cost, read[a.Id].Currency, read[a.Id].RepricedAt));
        Assert.Equal((2m, (DateTimeOffset?)null), (read[b.Id].Cost, read[b.Id].RepricedAt));
        Assert.Equal((0.25m, "USD", (DateTimeOffset?)repricedAt), (read[c.Id].Cost, read[c.Id].Currency, read[c.Id].RepricedAt));
        Assert.Equal(9m, Assert.Single(await ReadAllAsync(store, other, null, null, 100)).Cost);
    }

    public static async Task GenerationAggregationEqualsTheFoldAsync(IGenerationUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var rows = SeedGeneration(tenant);
        foreach (var row in rows) await store.RecordAsync(row, Ct);
        foreach (var row in SeedGeneration($"o-{Guid.NewGuid():N}").Take(20)) await store.RecordAsync(row, Ct);

        foreach (var (since, until) in Windows())
        {
            var window = rows.Where(row => row.Timestamp >= since && row.Timestamp < until).ToArray();
            var actual = await store.AggregateAsync(tenant, since, until, cancellationToken: Ct);

            Assert.Equal(UsageRollupFold.FromGeneration(window), UsageRollupFold.Ordered(actual.Rows));
            Assert.Equal(
                UsageRollupFold.CountByDay(window.Select(row => row.Timestamp)),
                await store.CountByDayAsync(tenant, since, until, Ct));
        }
    }

    public static async Task GenerationKeysetPagingAndDeleteBeforeAsync(IGenerationUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var tied = Enumerable.Range(0, 1_200)
            .Select(_ => new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0))
            .ToArray();
        var before = new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0.AddDays(-2));
        var after = new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0.AddDays(2));
        foreach (var row in tied.Concat([before, after])) await store.RecordAsync(row, Ct);
        await store.RecordAsync(new GenerationUsageRecord(Guid.NewGuid(), other, new GenerationUsageLineItem("image:per_image", "fal", 1m, 1m, 1m), Timestamp: Day0), Ct);

        async Task<List<GenerationUsageRecord>> ReadAll(DateTimeOffset? since, DateTimeOffset? until, int pageSize)
        {
            var all = new List<GenerationUsageRecord>();
            UsagePageCursor? cursor = null;
            for (;;)
            {
                var page = await store.ListPageAsync(tenant, since, until, cursor, pageSize, Ct);
                Assert.True(page.Count <= pageSize);
                all.AddRange(page);
                if (page.Count < pageSize) return all;
                cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
            }
        }

        var everything = await ReadAll(null, null, 500);
        Assert.Equal(1_202, everything.Count);
        Assert.Equal(1_202, everything.Select(row => row.Id).Distinct().Count());
        Assert.Equal(before.Id, everything[0].Id);
        Assert.Equal(after.Id, everything[^1].Id);
        Assert.Equal(everything.Select(row => row.Id), (await ReadAll(null, null, 77)).Select(row => row.Id));
        Assert.Equal(1_200, (await ReadAll(Day0.AddDays(-1), Day0.AddDays(1), 500)).Count);

        Assert.Equal(1, await store.DeleteBeforeAsync(tenant, Day0, 100, Ct));
        Assert.Equal(1_201, (await ReadAll(null, null, 500)).Count);
        Assert.Equal(0, await store.DeleteBeforeAsync(tenant, Day0, 100, Ct));
        Assert.Equal(50, await store.DeleteBeforeAsync(tenant, Day0.AddDays(1), 50, Ct));
    }

    public static async Task SessionsCreatedEqualsTheFoldAsync(IChatSessionStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var agentA = AgentId.Create();
        var agentB = AgentId.Create();
        var random = new Random(11);
        var sessions = new List<ChatSession>();
        string?[] users = ["u1", "u2", null, " u1 "];
        AgentId?[] agents = [agentA, agentB, null];
        for (var i = 0; i < 120; i++)
        {
            sessions.Add(new ChatSession(Guid.NewGuid(), tenant, Day0.AddDays(-1).AddMilliseconds(random.NextInt64(0, 4L * 24 * 3600 * 1000)), users[random.Next(users.Length)])
            {
                DefaultAgentId = agents[random.Next(agents.Length)]
            });
        }

        foreach (var edge in new[] { Day0.AddTicks(-1), Day0, Day0.AddTicks(1), Day0.AddDays(1).AddTicks(-1), Day0.AddDays(1) })
            sessions.Add(new ChatSession(Guid.NewGuid(), tenant, edge, "u1") { DefaultAgentId = agentA });
        sessions.Add(new ChatSession(Guid.NewGuid(), tenant, Day0.AddHours(3))); // no user, no default agent
        foreach (var session in sessions) await store.UpsertAsync(session, Ct);
        await store.UpsertAsync(new ChatSession(Guid.NewGuid(), other, Day0.AddHours(1), "u1") { DefaultAgentId = agentA }, Ct);

        foreach (var (since, until) in Windows())
        {
            var window = sessions.Where(session => session.CreatedAt >= since && session.CreatedAt < until).ToArray();

            var actual = await store.CountCreatedAsync(tenant, since, until, Ct);

            Assert.Equal(UsageRollupFold.FromSessions(window), UsageRollupFold.Ordered(actual));
            Assert.Equal(window.Length, actual.Sum(row => row.Measures.Sessions));
            Assert.All(actual, row => Assert.Equal(UsageRollupKind.SessionsStarted, row.Kind));
        }

        var none = (await store.CountCreatedAsync(tenant, Day0.AddHours(3), Day0.AddHours(3).AddMilliseconds(1), Ct)).Single();
        Assert.Equal((string.Empty, string.Empty), (none.UserId, none.AgentId));
    }
}
