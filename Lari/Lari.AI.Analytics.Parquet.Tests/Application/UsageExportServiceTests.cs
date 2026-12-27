using System.Text;
using System.Text.Json;
using Lari.AI.Analytics.Parquet.Application;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Analytics.Parquet.Tests.Application;

/// <summary>
/// The export service against in-memory stores and the local provider in a temp folder: the closed-day rule, deterministic keys and
/// idempotence, a late row, a repriced day, a provider failure in the middle, force, tenant isolation, the switches, the lease and the
/// status. The fake clock stands at 2026-11-27 10:00 UTC, so 2026-11-26 is the last closed day.
/// </summary>
public sealed class UsageExportServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateOnly D25 = ExportWorld.Day;
    private static readonly DateOnly D26 = new(2026, 11, 26);
    private static readonly DateOnly D27 = new(2026, 11, 27);

    private static async Task<ExportWorld> SeedAsync(ExportWorld world, DateOnly day, int ledger = 3, int generation = 2, bool rollup = true)
    {
        for (var i = 0; i < ledger; i++) await world.AddLedgerAsync(day, i + (day.Day * 100));
        for (var i = 0; i < generation; i++) await world.AddGenerationAsync(day, i + (day.Day * 100));
        if (rollup) await world.RollDayAsync(day);
        return world;
    }

    [Fact]
    public async Task AClosedDayIsExportedAsThreeDatasetsAndAManifest_AtTheDeterministicKeys()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);

        var result = await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Empty(result.Errors);
        Assert.Equal((1, 3, 3L + 2 + 2), (result.DaysExported, result.FilesWritten, result.RowsWritten)); // three part files; the manifest is not counted
        Assert.Equal(
        [
            "usage/v1/_manifest/date=2026-11-25.json",
            "usage/v1/dataset=generation/date=2026-11-25/part-v1-000001.parquet",
            "usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet",
            "usage/v1/dataset=rollup/date=2026-11-25/part-v1-000001.parquet",
        ], await world.KeysAsync());
        Assert.All(world.Resolver.Calls, call => Assert.Equal(("usage-export", "t1"), call));

        var manifest = await world.ManifestAsync(D25);
        Assert.Equal((1, "t1", "2026-11-25", 1, "initial", "hmac-sha256-hex"), (manifest.Schema, manifest.TenantId, manifest.Date, manifest.Version, manifest.Reason, manifest.UserKeyAlgorithm));
        Assert.Equal(new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc), manifest.ExportedAt);
        Assert.Equal(["generation", "ledger", "rollup"], manifest.Datasets.Keys.ToArray());
        var ledger = manifest.Datasets["ledger"];
        Assert.Equal(3, ledger.Rows);
        var part = Assert.Single(ledger.Parts);
        Assert.Equal(("usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet", 3L), (part.Key, part.Rows));
        Assert.True(part.Bytes > 0);
        Assert.Equal(DateTimeKind.Utc, part.MinTimestamp!.Value.Kind);
        Assert.True(part.MinTimestamp <= part.MaxTimestamp);
    }

    [Fact]
    public async Task TheManifestJsonUsesTheSpecKeys()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        using var json = JsonDocument.Parse(await world.ReadAsync("usage/v1/_manifest/date=2026-11-25.json"));
        var root = json.RootElement;

        Assert.Equal(
            ["schema", "tenantId", "date", "version", "exportedAt", "reason", "userKeyAlgorithm", "datasets"],
            root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.EndsWith("Z", root.GetProperty("exportedAt").GetString(), StringComparison.Ordinal);
        var firstPart = root.GetProperty("datasets").GetProperty("ledger").GetProperty("parts")[0];
        Assert.Equal(["key", "rows", "bytes", "minTimestamp", "maxTimestamp"], firstPart.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Fact]
    public async Task EveryCellOfTheExportedLedgerMatchesTheStore()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        var read = await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet");

        Assert.Equal(3, read.RowCount);
        var stored = await world.Ledger.ListAsync(ExportWorld.Tenant, limit: 100, cancellationToken: Ct);
        Assert.Equal(stored.Sum(row => (long)row.Tokens), read.Data["tokens"].Cast<long>().Sum());
        Assert.Equal(stored.Sum(row => row.Cost!.Value), read.Data["cost"].Cast<decimal?>().Sum());
        Assert.Equal(stored.OrderBy(row => row.Timestamp).ThenBy(row => row.Id).Select(row => row.Id.ToString("D")), read.Data["id"].Cast<string>());
        Assert.All(read.Data["user_key"].Cast<string>(), key => Assert.Matches("^[0-9a-f]{64}$", key));
        Assert.Equal("1", read.Metadata["lari.schema_version"]);
        Assert.Equal("3", read.Metadata["lari.row_count"]);
        Assert.Equal("2026-11-25", read.Metadata["lari.day"]);
    }

    [Fact]
    public async Task OnlyClosedDaysAreExported_TodayAndTheGraceWindowWait()
    {
        using var world = new ExportWorld();
        await SeedAsync(world, D25);
        await SeedAsync(world, D26);
        await SeedAsync(world, D27);
        world.Clock.Now = new DateTimeOffset(2026, 11, 27, 0, 59, 0, TimeSpan.Zero); // 59 minutes after midnight: D26 is still open

        var early = await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        world.Clock.Now = new DateTimeOffset(2026, 11, 27, 1, 0, 0, TimeSpan.Zero);
        var later = await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(1, early.DaysExported);
        Assert.Equal(1, later.DaysExported);
        var keys = await world.KeysAsync();
        Assert.Contains(keys, key => key.Contains("date=2026-11-25", StringComparison.Ordinal));
        Assert.Contains(keys, key => key.Contains("date=2026-11-26", StringComparison.Ordinal));
        Assert.DoesNotContain(keys, key => key.Contains("date=2026-11-27", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASecondRunWritesNothing_AndAForcedRunWritesTheSameNamesAndTheSameBytes()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var firstHashes = await world.HashesAsync();
        var putsAfterFirst = world.Storage.Puts;

        var second = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((0, 0), (second.DaysExported, second.FilesWritten));
        Assert.Equal(putsAfterFirst, world.Storage.Puts);

        var forced = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Force: true), Ct);

        Assert.Equal((1, 3), (forced.DaysExported, forced.FilesWritten));
        var forcedHashes = await world.HashesAsync();
        // The parts carry the manifest version, so the forced run writes the same names with v2 and deletes the v1 parts only after the new manifest.
        var renamed = firstHashes.Keys.Select(key => key.Replace("part-v1-", "part-v2-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(renamed, forcedHashes.Keys); // no duplicate ledger rows, no v1 part left
        foreach (var key in firstHashes.Keys.Where(key => key.EndsWith(".parquet", StringComparison.Ordinal)))
        {
            Assert.Equal(firstHashes[key], forcedHashes[key.Replace("part-v1-", "part-v2-", StringComparison.Ordinal)]); // the same bytes (a fixed clock)
        }

        var manifest = await world.ManifestAsync(D25);
        Assert.Equal((2, "forced"), (manifest.Version, manifest.Reason));
        Assert.Equal(3, (await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v2-000001.parquet")).RowCount);
    }

    [Fact]
    public async Task ALateRowMakesTheDayExportAgainWithAHigherManifestVersion_AndLeavesNoLeftoverPart()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        // A leftover of an earlier, longer export of this day must disappear.
        await world.Local.PutAsync(new StoredObject("usage/v1/dataset=ledger/date=2026-11-25/part-000009.parquet", [1, 2, 3], "application/octet-stream", 3), Ct);
        await world.AddLedgerAsync(D25, 999, tokens: 7); // the outbox replay writes a row stamped at the call time, after the day was exported

        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((1, 1), (result.DaysExported, result.FilesWritten)); // ledger only: generation and rollup were not touched
        var manifest = await world.ManifestAsync(D25);
        Assert.Equal((2, "late-rows"), (manifest.Version, manifest.Reason));
        Assert.Equal(4, manifest.Datasets["ledger"].Rows);
        Assert.Equal(["generation", "ledger", "rollup"], manifest.Datasets.Keys.ToArray());
        Assert.DoesNotContain(await world.KeysAsync(), key => key.EndsWith("part-000009.parquet", StringComparison.Ordinal));
        Assert.Equal(4, (await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v2-000001.parquet")).RowCount);
        Assert.DoesNotContain(await world.KeysAsync(), key => key.EndsWith("ledger/date=2026-11-25/part-v1-000001.parquet", StringComparison.Ordinal));
        var state = (await world.State.ListDaysAsync(ExportWorld.Tenant, D25, D25, Ct)).Single(s => s.Dataset == UsageExportDataset.Ledger);
        Assert.Equal((4L, 2), (state.Rows, state.ManifestVersion));
    }

    [Fact]
    public async Task ALateRowOnADayWhoseRawRowsWereDeletedDoesNotRewriteTheDayWithOnlyThatRow()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var before = await world.HashesAsync();

        // The retention deletes the raw rows of the day and moves the watermark past it; then a late row is stamped on that day.
        await world.Ledger.DeleteBeforeAsync(ExportWorld.Tenant, new DateTimeOffset(D26.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), 1000, Ct);
        await world.Rollups.SaveTenantStateAsync(new UsageRollupTenantState(ExportWorld.Tenant, null, null, D26, ExportWorld.RolledAt), Ct);
        await world.AddLedgerAsync(D25, 999);

        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(0, result.DaysExported);
        Assert.Equal(before, await world.HashesAsync());
        Assert.Equal(1, (await world.ManifestAsync(D25)).Version);
        Assert.Equal(3, (await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet")).RowCount);

        // Not even a forced run replaces the full file with the one late row.
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Force: true), Ct);
        Assert.Equal(3, (await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet")).RowCount);
    }

    [Fact]
    public async Task ADayIsSplitIntoPartsOfMaxRowsPerFile_AndEveryRowIsInExactlyOnePart()
    {
        using var world = new ExportWorld(options => options.MaxRowsPerFile = 1000);
        for (var i = 0; i < 2300; i++) await world.AddLedgerAsync(D25, i);
        var service = world.Service();

        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Datasets: [UsageExportDataset.Ledger]), Ct);

        Assert.Equal((1, 3, 2300L), (result.DaysExported, result.FilesWritten, result.RowsWritten));
        var manifest = await world.ManifestAsync(D25);
        Assert.Equal([1000L, 1000L, 300L], manifest.Datasets["ledger"].Parts.Select(part => part.Rows).ToArray());
        Assert.Equal(
            ["usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet", "usage/v1/dataset=ledger/date=2026-11-25/part-v1-000002.parquet", "usage/v1/dataset=ledger/date=2026-11-25/part-v1-000003.parquet"],
            manifest.Datasets["ledger"].Parts.Select(part => part.Key).ToArray());
        var ids = new List<string>();
        foreach (var part in manifest.Datasets["ledger"].Parts) ids.AddRange((await world.ReadParquetAsync(part.Key)).Data["id"].Cast<string>());
        Assert.Equal(2300, ids.Distinct().Count());
        Assert.Equal(ids, ids.Order(StringComparer.Ordinal).ToList()); // (timestamp, id) order across parts: the ids are time ordered here
    }

    [Fact]
    public async Task ARepricedDayIsExportedAgain_WhileOtherDaysAreNotTouched()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        await SeedAsync(world, D26);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var before = await world.HashesAsync();

        await world.State.InvalidateDaysAsync(ExportWorld.Tenant, [D25], Ct); // what the repricing action does for the changed days
        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((1, 3), (result.DaysExported, result.FilesWritten));
        var manifest = await world.ManifestAsync(D25);
        Assert.Equal((2, "repriced"), (manifest.Version, manifest.Reason));
        var after = await world.HashesAsync();
        // The repriced day has new parts under the version of its new manifest and none of the old ones; the other day is untouched.
        Assert.Equal(
            before.Keys.Select(key => key.Contains("date=2026-11-25/part-v1-", StringComparison.Ordinal) ? key.Replace("part-v1-", "part-v2-", StringComparison.Ordinal) : key).Order(StringComparer.Ordinal),
            after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(before["usage/v1/_manifest/date=2026-11-26.json"], after["usage/v1/_manifest/date=2026-11-26.json"]);
        Assert.Equal(1, (await world.ManifestAsync(D26)).Version);
    }

    [Fact]
    public async Task ARepricedDayWithRollupsOn_IsExportedInTwoSteps_TheRawDatasetsFirstAndTheRollupOnceTheJobRolledItAgain()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        // The repricing action: delete the export state of the day and mark its rollup dirty.
        await world.State.InvalidateDaysAsync(ExportWorld.Tenant, [D25], Ct);
        await world.Rollups.MarkDirtyAsync(ExportWorld.Tenant, [D25], Ct);
        var first = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((1, 2), (first.DaysExported, first.FilesWritten)); // ledger and generation; the dirty rollup waits
        var v2 = await world.ManifestAsync(D25);
        Assert.Equal((2, "repriced"), (v2.Version, v2.Reason));
        Assert.Equal(["generation", "ledger", "rollup"], v2.Datasets.Keys.ToArray()); // the old rollup part stays listed until it is replaced
        Assert.EndsWith("part-v2-000001.parquet", v2.Datasets["ledger"].Parts.Single().Key, StringComparison.Ordinal);
        Assert.EndsWith("part-v1-000001.parquet", v2.Datasets["rollup"].Parts.Single().Key, StringComparison.Ordinal);
        Assert.Contains("usage/v1/dataset=rollup/date=2026-11-25/part-v1-000001.parquet", await world.KeysAsync()); // still there for a reader of the manifest

        await world.RollDayAsync(D25, rolledAt: ExportWorld.RolledAt.AddHours(3)); // the job rebuilt the day from the new costs
        var second = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((1, 1), (second.DaysExported, second.FilesWritten));
        var v3 = await world.ManifestAsync(D25);
        Assert.Equal((3, "rolled"), (v3.Version, v3.Reason));
        Assert.Equal(["generation", "ledger", "rollup"], v3.Datasets.Keys.ToArray());
        Assert.EndsWith("part-v3-000001.parquet", v3.Datasets["rollup"].Parts.Single().Key, StringComparison.Ordinal);
        Assert.DoesNotContain("usage/v1/dataset=rollup/date=2026-11-25/part-v1-000001.parquet", await world.KeysAsync());
        Assert.Equal(0, (await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct)).DaysExported);
    }

    [Fact]
    public async Task ARolledAgainRollupDayIsExportedAgain_OnlyTheRollupDataset()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        await world.RollDayAsync(D25, rows: 3, rolledAt: ExportWorld.RolledAt.AddHours(5));
        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((1, 1), (result.DaysExported, result.FilesWritten));
        var manifest = await world.ManifestAsync(D25);
        Assert.Equal((2, "rolled", 3L), (manifest.Version, manifest.Reason, manifest.Datasets["rollup"].Rows));
        Assert.Equal(3, (await world.ReadParquetAsync("usage/v1/dataset=rollup/date=2026-11-25/part-v2-000001.parquet")).RowCount);
    }

    [Fact]
    public async Task ADirtyOrUnrolledDayIsNotExportedAsARollup_UntilTheJobRolledIt()
    {
        using var world = new ExportWorld();
        await SeedAsync(world, D25, rollup: false);
        var service = world.Service();

        var unrolled = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Datasets: [UsageExportDataset.Rollup]), Ct);
        await world.RollDayAsync(D25);
        await world.Rollups.MarkDirtyAsync(ExportWorld.Tenant, [D25], Ct);
        var dirty = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Datasets: [UsageExportDataset.Rollup]), Ct);
        await world.RollDayAsync(D25);
        var clean = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Datasets: [UsageExportDataset.Rollup]), Ct);

        Assert.Equal((0, 0, 1), (unrolled.DaysExported, dirty.DaysExported, clean.DaysExported));
    }

    [Fact]
    public async Task AProviderThatThrowsOnTheThirdFile_LeavesNoStateForTheDay_AndTheNextRunEndsWithTheSameFileSetAsAnUninterruptedRun()
    {
        string[] uninterrupted;
        using (var clean = new ExportWorld())
        {
            await SeedAsync(clean, D25);
            await SeedAsync(clean, D26);
            await clean.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
            uninterrupted = await clean.KeysAsync();
        }

        using var world = new ExportWorld(failOnPut: 3);
        await SeedAsync(world, D25);
        await SeedAsync(world, D26);
        var service = world.Service();

        var failed = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(0, failed.DaysExported);
        Assert.Contains("The provider is down.", Assert.Single(failed.Errors), StringComparison.Ordinal);
        Assert.Empty(await world.State.ListDaysAsync(ExportWorld.Tenant, D25, D26, Ct)); // no state for the day that failed
        var status = await world.State.GetStatusAsync(ExportWorld.Tenant, Ct);
        Assert.Equal((world.Clock.Now, (DateTimeOffset?)null), (status.LastRunAt, status.LastSuccessAt));
        Assert.Contains("The provider is down.", status.LastError, StringComparison.Ordinal);

        var resumed = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Empty(resumed.Errors);
        Assert.Equal(2, resumed.DaysExported);
        Assert.Equal(uninterrupted, await world.KeysAsync());
        Assert.Equal(1, (await world.ManifestAsync(D25)).Version); // the failed attempt never wrote a manifest
        Assert.Null((await world.State.GetStatusAsync(ExportWorld.Tenant, Ct)).LastError);
        Assert.False(Directory.EnumerateFiles(world.Options.ResolveTempPath()).Any(), "A temporary file was left behind.");
    }

    [Fact]
    public async Task AnotherTenantsRowsNeverAppear()
    {
        using var world = new ExportWorld();
        await SeedAsync(world, D25);
        await world.AddLedgerAsync(D25, 777, tenant: "t2", userId: "mallory", tokens: 31337);
        await world.AddGenerationAsync(D25, 888, tenant: "t2");
        await world.RollDayAsync(D25, rows: 5, tenant: "t2");

        await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        foreach (var key in (await world.KeysAsync()).Where(key => key.EndsWith(".parquet", StringComparison.Ordinal)))
        {
            var read = await world.ReadParquetAsync(key);
            Assert.All(read.Data["tenant_id"].Cast<string>(), tenant => Assert.Equal("t1", tenant));
        }

        Assert.Equal(3, (await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet")).RowCount);
        Assert.Empty(await world.State.ListDaysAsync("t2", D25, D25, Ct));
    }

    [Fact]
    public async Task TheDisabledHost_AndAModuleThatIsNotEnabled_ExportNothing()
    {
        using var hostOff = await SeedAsync(new ExportWorld(options => options.Enabled = false), D25);
        using var moduleOff = await SeedAsync(new ExportWorld { EnableModule = false }, D25);

        var a = await hostOff.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var b = await moduleOff.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal((0, 0), (a.DaysExported, a.FilesWritten));
        Assert.Equal((0, 0), (b.DaysExported, b.FilesWritten));
        Assert.Empty(await hostOff.KeysAsync());
        Assert.Empty(await moduleOff.KeysAsync());
        Assert.Empty(moduleOff.Resolver.Calls);
    }

    [Fact]
    public async Task ADisabledHostNeedsNoSecret_AndStillReportsItsStatus()
    {
        using var world = new ExportWorld(options =>
        {
            options.Enabled = false;
            options.UserKeySecret = null;
        });

        var service = world.Service();

        Assert.Null((await service.GetStatusAsync(ExportWorld.Tenant, Ct)).LastRunAt);
    }

    [Fact]
    public async Task TheDatasetsOfARequest_AreLimitedToTheOnesTheHostConfigures()
    {
        using var world = await SeedAsync(new ExportWorld(options => options.Datasets = [UsageExportDataset.Ledger, UsageExportDataset.Rollup]), D25);

        var result = await world.Service().RunAsync(
            ExportWorld.Tenant, new UsageExportRequest(Datasets: [UsageExportDataset.Generation, UsageExportDataset.Ledger]), Ct);

        Assert.Equal((1, 1), (result.DaysExported, result.FilesWritten)); // the ledger part only
        Assert.Equal(["ledger"], (await world.ManifestAsync(D25)).Datasets.Keys.ToArray());
    }

    [Fact]
    public async Task TheIntervalOfARequestBoundsTheDays()
    {
        using var world = new ExportWorld();
        await SeedAsync(world, new DateOnly(2026, 11, 20));
        await SeedAsync(world, D25);
        await SeedAsync(world, D26);
        var service = world.Service();

        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(Since: D25, Until: D25), Ct);

        Assert.Equal(1, result.DaysExported);
        Assert.All(await world.KeysAsync(), key => Assert.Contains("2026-11-25", key, StringComparison.Ordinal));

        var rest = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct); // the whole history from the oldest day
        Assert.Equal(2, rest.DaysExported);
    }

    [Fact]
    public async Task ARowThatArrivesWhileADayIsRead_MakesTheNextRunExportTheDayAgain()
    {
        using var world = await SeedAsync(new ExportWorld(), D25, generation: 0, rollup: false);
        var service = world.Service();
        world.Hooked.AfterPage = async () => await world.AddLedgerAsync(D25, 500);

        var first = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var second = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(3L, first.RowsWritten); // the state keeps what was written, not the count taken before
        Assert.Equal((1, 4L), (second.DaysExported, second.RowsWritten));
        Assert.Equal(4, (await world.ReadParquetAsync("usage/v1/dataset=ledger/date=2026-11-25/part-v2-000001.parquet")).RowCount);
    }

    [Fact]
    public async Task ARewriteLeavesTheListedPartsInPlaceUntilTheNewManifestIsStored()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var oldManifest = await world.ManifestAsync(D25);
        var oldPart = oldManifest.Datasets["ledger"].Parts.Single().Key;
        var oldBytes = (await world.HashesAsync())[oldPart];
        await world.AddLedgerAsync(D25, 999, tokens: 7);

        // A reader that holds the old manifest, and reads each part it lists when the new manifest is being stored.
        string? seenAtManifest = null;
        string? hashAtManifest = null;
        world.Storage.BeforePut = async key =>
        {
            if (!key.EndsWith("date=2026-11-25.json", StringComparison.Ordinal)) return;
            var keys = await world.KeysAsync();
            seenAtManifest = string.Join(",", keys.Where(candidate => candidate.Contains("dataset=ledger", StringComparison.Ordinal)));
            hashAtManifest = (await world.HashesAsync()).GetValueOrDefault(oldPart);
        };

        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal($"{oldPart},{oldPart.Replace("part-v1-", "part-v2-", StringComparison.Ordinal)}", seenAtManifest); // old part untouched, new part beside it, none deleted yet
        Assert.Equal(oldBytes, hashAtManifest);
        Assert.DoesNotContain(oldPart, await world.KeysAsync()); // deleted only after the manifest
    }

    [Fact]
    public async Task AFailureBeforeTheManifestLeavesTheOldDayReadable_AndTheNextRunCleansTheOrphans()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var oldManifest = await world.ManifestAsync(D25);
        await world.AddLedgerAsync(D25, 999, tokens: 7);
        world.Storage.FailOnPut = world.Storage.Puts + 2; // the new ledger part is stored, the manifest is not

        var failed = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Single(failed.Errors);
        var manifestAfterFailure = await world.ManifestAsync(D25);
        Assert.Equal(oldManifest.Version, manifestAfterFailure.Version);
        foreach (var part in manifestAfterFailure.Datasets.Values.SelectMany(dataset => dataset.Parts))
        {
            Assert.Equal(part.Rows, (await world.ReadParquetAsync(part.Key)).RowCount); // every part the manifest lists is still there and complete
        }

        world.Storage.FailOnPut = 0;
        var retried = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Empty(retried.Errors);
        var manifest = await world.ManifestAsync(D25);
        Assert.Equal(2, manifest.Version);
        var listed = manifest.Datasets.Values.SelectMany(dataset => dataset.Parts).Select(part => part.Key).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(listed, (await world.KeysAsync()).Where(key => key.EndsWith(".parquet", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task TheStatusCountsFilesAndRows_AndAFailureKeepsTheLastSuccess()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var first = await service.GetStatusAsync(ExportWorld.Tenant, Ct);

        world.Clock.Now = world.Clock.Now.AddDays(1);
        await SeedAsync(world, D26);
        world.Storage.FailOnPut = world.Storage.Puts + 1;
        var failed = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        var afterFailure = await service.GetStatusAsync(ExportWorld.Tenant, Ct);

        Assert.Equal((3L, 7L, (DateTimeOffset?)new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero)), (first.FilesWritten, first.RowsWritten, first.LastSuccessAt));
        Assert.Single(failed.Errors);
        Assert.Equal(first.LastSuccessAt, afterFailure.LastSuccessAt);
        Assert.Equal(world.Clock.Now, afterFailure.LastRunAt);
        Assert.NotNull(afterFailure.LastError);
        Assert.Equal((3L, 7L), (afterFailure.FilesWritten, afterFailure.RowsWritten));
    }

    [Fact]
    public async Task ARunTakesTheLeaseOfTheTenant_AndReleasesIt()
    {
        using var world = await SeedAsync(new ExportWorld { Locks = new FakeLocks() }, D25);

        await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(["usage-export:t1"], world.Locks!.Keys);
        Assert.Equal(1, world.Locks.Released);
    }

    [Fact]
    public async Task ARunWhileAnotherHoldsTheLease_ThrowsInProgress_AndWritesNothing()
    {
        using var world = await SeedAsync(new ExportWorld { Locks = new FakeLocks { Busy = true } }, D25);

        var thrown = await Assert.ThrowsAsync<UsageExportInProgressException>(
            async () => await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct));

        Assert.Equal("t1", thrown.TenantId);
        Assert.Empty(await world.KeysAsync());
    }

    [Fact]
    public async Task ALostLeaseBetweenDaysStopsTheRun_AndTheNextRunResumes()
    {
        using var world = new ExportWorld { Locks = new FakeLocks { RenewFails = true } };
        await SeedAsync(world, D25);
        await SeedAsync(world, D26);
        var service = world.Service();

        var first = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);
        world.Locks!.RenewFails = false;
        var second = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(1, first.DaysExported);
        Assert.Contains("lease", Assert.Single(first.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, second.DaysExported);
    }

    [Fact]
    public async Task ASecondRunInTheSameProcess_WhileOneIsRunning_ThrowsInProgress()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = world.Service();
        var gate = new TaskCompletionSource();
        var inside = new TaskCompletionSource();
        world.Hooked.AfterPage = async () =>
        {
            inside.SetResult();
            await gate.Task;
        };

        var running = service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct).AsTask();
        await inside.Task;

        await Assert.ThrowsAsync<UsageExportInProgressException>(async () => await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct));
        gate.SetResult();
        Assert.Equal(1, (await running).DaysExported);
    }

    [Fact]
    public async Task ANoteAboutTheStorageFailure_IsReportedWhenNoProviderResolves()
    {
        using var world = await SeedAsync(new ExportWorld(), D25);
        var service = new UsageExportService(
            world.State, new ThrowingResolver(), world.Options, world.Hooked, world.Generation, world.Rollups, world.Modules, null, world.Clock);
        await world.Modules.UpsertAsync(new ModuleEnablementRecord(ExportWorld.Tenant, UsageExportServiceExtensions.ModuleName, true, world.Clock.Now, "t"), Ct);

        var result = await service.RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        Assert.Equal(0, result.DaysExported);
        Assert.Contains("usage-export", Assert.Single(result.Errors), StringComparison.Ordinal);
        Assert.NotNull((await world.State.GetStatusAsync(ExportWorld.Tenant, Ct)).LastError);
    }

    private sealed class ThrowingResolver : Lari.AI.Storage.Application.IStorageUsageResolver
    {
        public Task<Lari.AI.Storage.Ports.IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
            => throw new StorageProviderNotConfiguredException("storage-local", $"No provider is configured for the usage {usage}.");
    }

    [Fact]
    public async Task TheExportedFilesNeverContainARawUserId()
    {
        using var world = new ExportWorld();
        await world.AddLedgerAsync(D25, 1, userId: "alice@example.com");
        await world.AddGenerationAsync(D25, 1);
        await world.RollDayAsync(D25);

        await world.Service().RunAsync(ExportWorld.Tenant, new UsageExportRequest(), Ct);

        foreach (var key in await world.KeysAsync())
        {
            Assert.True(((ReadOnlySpan<byte>)await world.ReadAsync(key)).IndexOf(Encoding.UTF8.GetBytes("alice@example.com")) < 0, key);
        }
    }
}
