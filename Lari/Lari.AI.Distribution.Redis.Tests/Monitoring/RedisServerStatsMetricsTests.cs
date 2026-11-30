using System.Diagnostics.Metrics;
using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.Runs;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Monitoring;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RedisProcessWideGaugesCollection
{
    public const string Name = "Redis gauges (process-wide latest reading)";
}

/// <summary>The clients and stats figures of <c>INFO</c> and the bus streams reach the <c>lari.redis.*</c> instruments.</summary>
[Collection(RedisProcessWideGaugesCollection.Name)]
public sealed class RedisServerStatsMetricsTests
{
    private const string Info =
        "# Memory\r\nused_memory:268435456\r\nmaxmemory:536870912\r\n"
        + "# Clients\r\nconnected_clients:12\r\nblocked_clients:3\r\n"
        + "# Stats\r\ninstantaneous_ops_per_sec:420\r\nkeyspace_hits:9000\r\nkeyspace_misses:1000\r\nevicted_keys:7\r\nrdb_last_load_keys_expired:0\r\n";

    [Fact]
    public void TheInfoText_GivesTheClientsAndStatsFigures()
    {
        var snapshot = RedisMemorySnapshot.FromInfo(Info, feedStreamLengths: [10, 20], feedStreamCap: 200_000);

        var stats = Assert.IsType<RedisServerStats>(snapshot.Stats);
        Assert.Equal(420, stats.OpsPerSecond);
        Assert.Equal(9000, stats.KeyspaceHits);
        Assert.Equal(1000, stats.KeyspaceMisses);
        Assert.Equal(7, stats.EvictedKeys);
        Assert.Equal(3, stats.BlockedClients);
        Assert.Equal(12, stats.ConnectedClients);
        Assert.Equal(268_435_456, snapshot.UsedBytes);
        Assert.Equal([10, 20], snapshot.FeedStreamLengths);
    }

    [Fact]
    public void AMemoryOnlyText_HasNoStats()
    {
        Assert.Null(RedisMemorySnapshot.FromInfo("used_memory:1000\r\nmaxmemory:0\r\n").Stats);
    }

    [Fact]
    public async Task APoll_ReachesTheInstrumentsWithTheStreamLabelFromTheFixedPartitionNames()
    {
        var probe = new RedisMemoryProbe(
            _ => Task.FromResult(RedisMemorySnapshot.FromInfo(Info, feedStreamLengths: [10, 20, 30], feedStreamCap: 200_000)),
            new RedisEventBusOptions());
        await probe.PollAsync(TestContext.Current.CancellationToken);

        var seen = Collect();

        Assert.Equal(420, Assert.Single(seen["lari.redis.ops_per_second"]).Value);
        Assert.Equal(3, Assert.Single(seen["lari.redis.blocked_clients"]).Value);
        Assert.Equal(12, Assert.Single(seen["lari.redis.connected_clients"]).Value);
        Assert.Equal(9000, Assert.Single(seen["lari.redis.keyspace.hits"]).Value);
        Assert.Equal(1000, Assert.Single(seen["lari.redis.keyspace.misses"]).Value);
        Assert.Equal(7, Assert.Single(seen["lari.redis.evicted_keys"]).Value);
        Assert.Equal(
            ["feed-0=10", "feed-1=20", "feed-2=30"],
            seen["lari.redis.stream.length"].Select(static m => $"{m.Stream}={m.Value}").Order().ToArray());
        Assert.All(seen["lari.redis.stream.cap"], static m => Assert.Equal(200_000, m.Value));
        Assert.Equal(3, seen["lari.redis.stream.cap"].Count);
        // No instrument carries a label other than stream.
        Assert.All(seen.Values.SelectMany(static m => m), static m => Assert.True(m.Stream is null || m.Stream.StartsWith("feed-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WhenRedisIsDown_TheNewInstrumentsReportNothingInsteadOfZero()
    {
        var probe = new RedisMemoryProbe(_ => throw new InvalidOperationException("down"), new RedisEventBusOptions());
        await probe.PollAsync(TestContext.Current.CancellationToken);

        var seen = Collect();

        foreach (var name in new[] { "lari.redis.ops_per_second", "lari.redis.keyspace.hits", "lari.redis.stream.length", "lari.redis.stream.cap", "lari.redis.evicted_keys" })
        {
            Assert.False(seen.TryGetValue(name, out var measurements) && measurements.Count > 0, name);
        }
    }

    private sealed record Seen(long Value, string? Stream);

    private static Dictionary<string, List<Seen>> Collect()
    {
        var seen = new Dictionary<string, List<Seen>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == RedisDiagnostics.MeterName) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? stream = null;
            foreach (var tag in tags) if (tag.Key == "stream") stream = tag.Value?.ToString();
            if (!seen.TryGetValue(instrument.Name, out var list)) seen[instrument.Name] = list = [];
            list.Add(new Seen(value, stream));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return seen;
    }
}
