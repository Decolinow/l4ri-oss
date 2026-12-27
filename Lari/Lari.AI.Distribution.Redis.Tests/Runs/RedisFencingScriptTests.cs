using System.Reflection;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Runs;

/// <summary>
/// Offline checks of the Redis fencing adapters against a recording stand-in for the connection: which script and which
/// keys and arguments each call sends, and how the script's reply maps to the result. The Lua itself is not executed here;
/// the durable contract tests in <c>Lari.AI.Persistence.Integration.Tests</c> run it against a real Redis only when
/// <c>LARI_TEST_REDIS</c> is set.
/// </summary>
public sealed class RedisFencingScriptTests
{
    [Theory]
    [InlineData(true, 1L)]
    [InlineData(false, 0L)]
    public async Task The_script_is_told_whether_to_write_the_feed(bool enabled, long flag)
    {
        var (connection, database) = Connect(scriptReply: 1);
        var bus = new RedisRunEventBus(connection, Options.Create(new RedisEventBusOptions { FeedEnabled = enabled }));

        await bus.PublishAsync(Event(AgentRunId.Create(), 2), TestContext.Current.CancellationToken);

        Assert.Equal(flag, (long)Assert.Single(database.Scripts).Values[11]);
        Assert.Contains("if ARGV[12] == '1' then", RedisRunEventBus.PublishScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bus_without_the_feed_refuses_its_readers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (connection, _) = Connect(scriptReply: 1);
        var bus = new RedisRunEventBus(connection, Options.Create(new RedisEventBusOptions { FeedEnabled = false }));

        Assert.False(((IRunEventFeed)bus).IsAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in bus.ConsumePartitionAsync(0, "c", ct)) { }
        });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in bus.SubscribeAsync(AgentRunId.Empty, cancellationToken: ct)) { }
        });
    }

    [Fact]
    public async Task Acknowledged_entries_are_trimmed_only_once_a_partition_is_past_its_soft_cap()
    {
        var (connection, database) = Connect(scriptReply: 1);
        var options = new RedisEventBusOptions();
        var bus = new RedisRunEventBus(connection, Options.Create(options));

        database.StreamLength = options.AllRunsStreamMaxLength;
        await bus.TrimAcknowledgedAsync(database.Self, "feed", options.FeedGroup, "7-0");
        Assert.Empty(database.Trims);

        database.StreamLength = options.AllRunsStreamMaxLength + 1;
        await bus.TrimAcknowledgedAsync(database.Self, "feed", options.FeedGroup, "7-0");
        Assert.Equal("7-0", Assert.Single(database.Trims));
    }

    internal static (IConnectionMultiplexer Connection, RecordingDatabase Database) Connect(long scriptReply)
    {
        var database = DispatchProxy.Create<IDatabase, RecordingDatabase>();
        var recording = (RecordingDatabase)(object)database;
        recording.ScriptReply = scriptReply;
        var connection = DispatchProxy.Create<IConnectionMultiplexer, ConnectionStandIn>();
        ((ConnectionStandIn)(object)connection).Database = database;
        return (connection, recording);
    }

    private static AgentRunEvent Event(AgentRunId runId, long sequence)
        => new(AgentRunEventType.OutputDeltaProduced, "delta", DateTimeOffset.UtcNow) { RunId = runId, Sequence = sequence };

    [Fact]
    public async Task A_fenced_publication_is_one_script_over_the_fence_the_run_stream_and_a_feed_partition()
    {
        var (connection, database) = Connect(scriptReply: 1);
        var bus = new RedisRunEventBus(connection);
        var runId = AgentRunId.Create();

        var accepted = await bus.TryPublishAsync(Event(runId, 12), fencingToken: 3, TestContext.Current.CancellationToken);

        Assert.True(accepted);
        var call = Assert.Single(database.Scripts);
        Assert.Equal(RedisRunEventBus.PublishScript, call.Script);
        Assert.Equal($"lari:run:fence:{runId}", (string?)call.Keys[0]);
        Assert.Equal($"lari:run:events:{runId}", (string?)call.Keys[1]);
        var partition = RedisRunEventBus.PartitionOf(runId, new RedisEventBusOptions().FeedPartitions);
        Assert.Equal($"lari:run:events:feed:{partition}", (string?)call.Keys[2]);
        Assert.Equal(3L, (long)call.Values[0]);
        Assert.Equal("OutputDeltaProduced", (string?)call.Values[1]);
        Assert.Equal(12L, (long)call.Values[2]);
        Assert.Contains("\"delta\"", (string?)call.Values[3]);
        Assert.Equal(2_000L, (long)call.Values[4]);
        Assert.Equal(200_000L, (long)call.Values[5]);
        Assert.Equal((long)TimeSpan.FromHours(24).TotalSeconds, (long)call.Values[6]);
        Assert.Equal(1L, (long)call.Values[8]);
        Assert.Equal(runId.ToString(), (string?)call.Values[9]);
        Assert.Equal(partition, (int)call.Values[10]);
        Assert.Equal(0, database.StreamAdds);
    }

    [Fact]
    public async Task A_publication_the_script_refuses_is_reported_as_refused()
    {
        var (connection, _) = Connect(scriptReply: 0);
        var bus = new RedisRunEventBus(connection);

        Assert.False(await bus.TryPublishAsync(Event(AgentRunId.Create(), 2), fencingToken: 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_unfenced_publication_runs_the_same_script_with_token_zero()
    {
        var (connection, database) = Connect(scriptReply: 1);
        var bus = new RedisRunEventBus(connection);

        await bus.PublishAsync(Event(AgentRunId.Create(), 2), TestContext.Current.CancellationToken);

        var call = Assert.Single(database.Scripts);
        Assert.Equal(0L, (long)call.Values[0]);
        Assert.Equal(0, database.StreamAdds);
    }

    [Fact]
    public async Task A_terminal_event_sets_the_short_expiry_and_any_other_the_active_one()
    {
        var (connection, database) = Connect(scriptReply: 1);
        var bus = new RedisRunEventBus(connection);
        var runId = AgentRunId.Create();

        await bus.PublishAsync(Event(runId, 2), TestContext.Current.CancellationToken);
        await bus.PublishAsync(
            new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 3 },
            TestContext.Current.CancellationToken);

        Assert.Equal((long)TimeSpan.FromHours(2).TotalMilliseconds, (long)database.Scripts[0].Values[7]);
        Assert.Equal((long)TimeSpan.FromMinutes(1).TotalMilliseconds, (long)database.Scripts[1].Values[7]);
    }

    [Fact]
    public async Task Above_the_watermark_a_delta_skips_the_run_stream_and_other_events_do_not()
    {
        var (connection, database) = Connect(scriptReply: 1);
        var bus = new RedisRunEventBus(connection, pressure: new FixedPressure(true));
        var runId = AgentRunId.Create();

        await bus.PublishAsync(Event(runId, 2), TestContext.Current.CancellationToken);
        await bus.PublishAsync(
            new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 3 },
            TestContext.Current.CancellationToken);

        Assert.Equal(0L, (long)database.Scripts[0].Values[8]);
        Assert.Equal(1L, (long)database.Scripts[1].Values[8]);
    }

    [Fact]
    public void A_run_always_lands_in_the_same_partition_and_the_partitions_are_used()
    {
        var runIds = Enumerable.Range(0, 400).Select(_ => AgentRunId.Create()).ToList();

        Assert.All(runIds, id =>
        {
            var partition = RedisRunEventBus.PartitionOf(id, 4);
            Assert.InRange(partition, 0, 3);
            Assert.Equal(partition, RedisRunEventBus.PartitionOf(id, 4));
        });
        Assert.Equal(4, runIds.Select(id => RedisRunEventBus.PartitionOf(id, 4)).Distinct().Count());
        Assert.All(runIds, id => Assert.Equal(0, RedisRunEventBus.PartitionOf(id, 1)));
    }

    private sealed class FixedPressure(bool above) : Lari.AI.Distribution.Redis.Monitoring.IRedisMemoryPressure
    {
        public bool IsAboveHighWatermark => above;
    }

    [Fact]
    public async Task Fencing_a_run_records_the_token_and_maps_the_reply()
    {
        var runId = AgentRunId.Create();
        var (acceptedConnection, acceptedDatabase) = Connect(scriptReply: 1);
        Assert.True(await new RedisRunEventBus(acceptedConnection).TryFenceAsync(runId, 4, TestContext.Current.CancellationToken));
        var call = Assert.Single(acceptedDatabase.Scripts);
        Assert.Equal(RedisRunEventBus.FenceScript, call.Script);
        Assert.Equal($"lari:run:fence:{runId}", (string?)Assert.Single(call.Keys));
        Assert.Equal(4L, (long)call.Values[0]);

        var (staleConnection, _) = Connect(scriptReply: 0);
        Assert.False(await new RedisRunEventBus(staleConnection).TryFenceAsync(runId, 4, TestContext.Current.CancellationToken));

        var (noTokenConnection, noTokenDatabase) = Connect(scriptReply: 0);
        Assert.True(await new RedisRunEventBus(noTokenConnection).TryFenceAsync(runId, RunFencing.Unfenced, TestContext.Current.CancellationToken));
        Assert.Empty(noTokenDatabase.Scripts);
    }

    [Fact]
    public async Task Acquiring_the_lease_returns_the_epoch_the_script_drew_and_nothing_when_the_lease_is_held()
    {
        var (connection, database) = Connect(scriptReply: 7);
        var locks = new RedisDistributedLockService(connection);

        var handle = await locks.AcquireLockAsync("run_lock:abc", TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        Assert.NotNull(handle);
        Assert.Equal(7, handle!.FencingToken);
        var call = Assert.Single(database.Scripts);
        Assert.Equal("lari:lock:run_lock:abc", (string?)call.Keys[0]);
        Assert.Equal("lari:lock:epoch:run_lock:abc", (string?)call.Keys[1]);
        Assert.Equal(handle.OwnerToken, (string?)call.Values[0]);
        Assert.Equal(300_000L, (long)call.Values[1]);
        Assert.Equal((long)TimeSpan.FromHours(24).TotalSeconds, (long)call.Values[2]);
        Assert.Contains("redis.call('time')", call.Script, StringComparison.Ordinal);
        Assert.Contains("redis.call('expire', KEYS[2], ARGV[3])", call.Script, StringComparison.Ordinal);

        var (heldConnection, _) = Connect(scriptReply: 0);
        Assert.Null(await new RedisDistributedLockService(heldConnection)
            .AcquireLockAsync("run_lock:abc", TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken));
    }

    public sealed record ScriptCall(string Script, RedisKey[] Keys, RedisValue[] Values);

    /// <summary>An <see cref="IDatabase"/> that records scripts and stream appends and answers every script with one number.</summary>
    public class RecordingDatabase : DispatchProxy
    {
        public long ScriptReply { get; set; }

        public List<ScriptCall> Scripts { get; } = [];

        public int StreamAdds { get; private set; }

        public long StreamLength { get; set; }

        public List<string> Trims { get; } = [];

        public IDatabase Self => (IDatabase)(object)this;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            ArgumentNullException.ThrowIfNull(args);
            switch (targetMethod.Name)
            {
                case "ScriptEvaluateAsync" when args[0] is string script:
                    Scripts.Add(new ScriptCall(script, (RedisKey[])args[1]!, (RedisValue[])args[2]!));
                    return Task.FromResult(RedisResult.Create((RedisValue)ScriptReply, ResultType.Integer));
                case "StreamAddAsync":
                    StreamAdds++;
                    return Task.FromResult((RedisValue)"1-0");
                case "StreamLengthAsync":
                    return Task.FromResult(StreamLength);
                case "StreamTrimByMinIdAsync":
                    Trims.Add(((RedisValue)args[1]!).ToString());
                    return Task.FromResult(1L);
            }

            var returnType = targetMethod.ReturnType;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var value = returnType.GetGenericArguments()[0].IsValueType
                    ? Activator.CreateInstance(returnType.GetGenericArguments()[0])
                    : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(returnType.GetGenericArguments()[0]).Invoke(null, [value]);
            }

            return returnType == typeof(Task) ? Task.CompletedTask : returnType.IsValueType && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
        }
    }

    public class ConnectionStandIn : DispatchProxy
    {
        public IDatabase? Database { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "GetDatabase" ? Database : throw new NotSupportedException(targetMethod?.Name);
    }
}
