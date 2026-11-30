using Lari.AI.Core.Status.Domain;
using Lari.AI.Extensions.Web.Status;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class DiskStorageStatisticsSourceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lari-disk-stats-{Guid.NewGuid():N}");

    public DiskStorageStatisticsSourceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string Area(string name, int files, int size)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        for (var i = 0; i < files; i++)
        {
            File.WriteAllBytes(Path.Combine(directory, $"{i}.bin"), new byte[size]);
        }

        return directory;
    }

    private static StorageStatisticsContext Host() => new("default", true, DateTimeOffset.UtcNow, new StatusThresholds(), IncludeTenant: false);

    private static Func<string, DriveSpace?> Drive(long total, long free) => _ => new DriveSpace(total, free);

    [Fact]
    public async Task CountsTheFilesAndBytesOfEachAreaAndNamesNoPath()
    {
        var workspace = Area("workspace", 3, 10);
        var tools = Area("tools", 2, 100);
        var source = new DiskStorageStatisticsSource(
            () => [new("agent-files", workspace, "workspace", []), new("tool-output", tools, "workspace", [])],
            Drive(1000, 900));

        var card = await source.CollectAsync(Host(), Ct);

        var rows = card.Tables.Single(table => table.Key == "areas").Rows;
        Assert.Equal(3L, rows.Single(row => (string)row["usage"]! == "agent-files")["files"]);
        Assert.Equal(200L, rows.Single(row => (string)row["usage"]! == "tool-output")["bytes"]);
        Assert.Equal(5d, card.Totals.Single(metric => metric.Key == "files").Value);
        Assert.DoesNotContain(_root, System.Text.Json.JsonSerializer.Serialize(card), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(900, StatusSeverity.Ok)]
    [InlineData(140, StatusSeverity.Amber)]
    [InlineData(40, StatusSeverity.Red)]
    public async Task FreeBelowFifteenPercentIsAmberAndBelowFiveRed(long free, StatusSeverity expected)
    {
        var workspace = Area("workspace", 1, 1);
        var source = new DiskStorageStatisticsSource(() => [new("agent-files", workspace, "workspace", [])], Drive(1000, free));

        var card = await source.CollectAsync(Host(), Ct);

        Assert.Equal(expected, card.Severity);
        Assert.NotNull(card.Limit);
        Assert.Equal(1000d - free, card.Limit!.Used);
        Assert.Equal(1000d, card.Limit.Max);
    }

    [Fact]
    public async Task WalkStopsAtTheFileCapAndSaysTruncated()
    {
        var workspace = Area("workspace", 10, 1);
        var source = new DiskStorageStatisticsSource(() => [new("agent-files", workspace, "workspace", [])], Drive(1000, 900), maxFiles: 4);

        var card = await source.CollectAsync(Host(), Ct);

        var row = card.Tables.Single(table => table.Key == "areas").Rows.Single();
        Assert.Equal(4L, row["files"]);
        Assert.Equal("truncated", row["status"]);
        Assert.True(card.Tables.Single(table => table.Key == "areas").Truncated);
        Assert.NotNull(card.Note);
    }

    [Fact]
    public async Task AFolderAnotherAreaCountsIsNotCountedTwice()
    {
        var workspace = Area("workspace", 2, 10);
        Area(Path.Combine("workspace", "sessions"), 5, 10);
        var source = new DiskStorageStatisticsSource(
            () => [new("cli-workspace", workspace, "cli", ["sessions"]), new("cli-sessions", Path.Combine(workspace, "sessions"), "cli", [])],
            Drive(1000, 900));

        var card = await source.CollectAsync(Host(), Ct);

        var rows = card.Tables.Single(table => table.Key == "areas").Rows;
        Assert.Equal(2L, rows.Single(row => (string)row["usage"]! == "cli-workspace")["files"]);
        Assert.Equal(5L, rows.Single(row => (string)row["usage"]! == "cli-sessions")["files"]);
    }

    [Fact]
    public async Task AnAreaThatDoesNotExistYetIsNotAnError()
    {
        var source = new DiskStorageStatisticsSource(() => [new("tool-output", Path.Combine(_root, "missing"), "workspace", [])], Drive(1000, 900));

        var card = await source.CollectAsync(Host(), Ct);

        Assert.Equal(StorageSourceState.Ok, card.State);
        Assert.Equal("not created yet", card.Tables.Single(table => table.Key == "areas").Rows.Single()["status"]);
    }

    [Fact]
    public async Task WithoutAreasTheSourceIsNotConfigured()
    {
        var card = await new DiskStorageStatisticsSource(() => []).CollectAsync(Host(), Ct);

        Assert.Equal(StorageSourceState.NotConfigured, card.State);
    }

    [Fact]
    public async Task TheTenantPartHoldsNothing()
    {
        var workspace = Area("workspace", 1, 1);
        var source = new DiskStorageStatisticsSource(() => [new("agent-files", workspace, "workspace", [])], Drive(1000, 900));

        var card = await source.CollectAsync(new StorageStatisticsContext("t", false, DateTimeOffset.UtcNow, new StatusThresholds()), Ct);

        Assert.Empty(card.Totals);
        Assert.Empty(card.Tables);
    }
}
