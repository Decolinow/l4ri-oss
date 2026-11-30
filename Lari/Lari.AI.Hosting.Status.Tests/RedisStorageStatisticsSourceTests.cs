using Lari.AI.Hosting.Status;
using Lari.AI.Core.Status.Domain;
using Xunit;

namespace Lari.AI.Hosting.Status.Tests;

/// <summary>The Redis card from a canned <c>INFO</c> reply (no server).</summary>
public sealed class RedisStorageStatisticsSourceTests
{
    private const long Mb = 1024 * 1024;

    private static Dictionary<string, string> Info(long used, long max) => new()
    {
        ["used_memory"] = used.ToString(),
        ["maxmemory"] = max.ToString(),
        ["evicted_keys"] = "0",
        ["uptime_in_seconds"] = "3600",
        ["db0"] = "keys=12,expires=1,avg_ttl=0",
        ["db1"] = "keys=3,expires=0,avg_ttl=0"
    };

    private static StorageSourceStatistics Map(Dictionary<string, string> info)
        => RedisStorageStatisticsSource.Map(info, new StatusThresholds(), 1);

    [Fact]
    public void MemoryOverEightyPercentIsAmber()
    {
        var card = Map(Info(used: 52 * Mb, max: 64 * Mb));

        Assert.Equal(StatusSeverity.Amber, card.Severity);
        Assert.NotNull(card.Limit);
        Assert.Equal(64d * Mb, card.Limit!.Max);
        Assert.Equal(StorageUnit.Bytes, card.Limit.Unit);
    }

    [Fact]
    public void MemoryUnderTheThresholdIsOk()
        => Assert.Equal(StatusSeverity.Ok, Map(Info(used: 10 * Mb, max: 64 * Mb)).Severity);

    [Fact]
    public void AFullMemoryIsRed()
        => Assert.Equal(StatusSeverity.Red, Map(Info(used: 64 * Mb, max: 64 * Mb)).Severity);

    [Fact]
    public void NoMaxmemoryHasNoLimit()
    {
        var card = Map(Info(used: 500 * Mb, max: 0));

        Assert.Null(card.Limit);
        Assert.Equal(StatusSeverity.Ok, card.Severity);
        Assert.Contains("no limit", card.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheKeysAreTheSumOfTheDatabases()
        => Assert.Equal(15d, Map(Info(1, 0)).Totals.Single(metric => metric.Key == "keys").Value);

    [Fact]
    public void AnEmptyKeyspaceHasNoKeys()
    {
        var info = Info(1, 0);
        info.Remove("db0");
        info.Remove("db1");

        Assert.Equal(0d, Map(info).Totals.Single(metric => metric.Key == "keys").Value);
    }

    [Fact]
    public async Task TheTenantPartHoldsNothing()
    {
        var source = new RedisStorageStatisticsSource(_ => Task.FromResult<IReadOnlyDictionary<string, string>>(Info(1, 0)));

        var card = await source.CollectAsync(new StorageStatisticsContext("t", false, DateTimeOffset.UtcNow, new StatusThresholds()), TestContext.Current.CancellationToken);

        Assert.Empty(card.Totals);
    }

    [Fact]
    public void ParseInfo_ReadsTheKeyValueLinesAndSkipsHeaders()
    {
        var text = "# Memory\r\nused_memory:1048576\r\nmaxmemory:67108864\r\n\r\n# Keyspace\r\ndb0:keys=12,expires=1,avg_ttl=0\r\n";

        var info = RedisStorageStatisticsSource.ParseInfo(text);

        Assert.Equal("1048576", info["used_memory"]);
        Assert.Equal("keys=12,expires=1,avg_ttl=0", info["db0"]);
        Assert.DoesNotContain("# Memory", info.Keys);
        Assert.Equal(StorageSourceState.Ok, Map(new Dictionary<string, string>(info)).State);
    }
}
