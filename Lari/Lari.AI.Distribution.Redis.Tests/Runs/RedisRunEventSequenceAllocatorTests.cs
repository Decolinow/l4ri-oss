using Lari.AI.Core.Runs.Domain;
using Lari.AI.Distribution.Redis.Runs;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Runs;

public sealed class RedisRunEventSequenceAllocatorTests
{
    [Fact]
    public async Task OneScriptCallOverTheRunsCounterWithTheFloorAndTheTtl()
    {
        var (connection, database) = RedisFencingScriptTests.Connect(scriptReply: 42);
        var allocator = new RedisRunEventSequenceAllocator(connection);
        var runId = AgentRunId.Create();

        var next = await allocator.NextAsync(runId, atLeast: 40, TestContext.Current.CancellationToken);

        Assert.Equal(42, next);
        var call = Assert.Single(database.Scripts);
        Assert.Equal(RedisRunEventSequenceAllocator.AllocateScript, call.Script);
        Assert.Equal($"lari:run:seq:{runId}", (string?)Assert.Single(call.Keys));
        Assert.Equal(40L, (long)call.Values[0]);
        Assert.Equal((long)TimeSpan.FromHours(24).TotalSeconds, (long)call.Values[1]);
    }

    [Fact]
    public async Task ANegativeFloorIsTreatedAsZero()
    {
        var (connection, database) = RedisFencingScriptTests.Connect(scriptReply: 1);

        await new RedisRunEventSequenceAllocator(connection).NextAsync(AgentRunId.Create(), atLeast: -5, TestContext.Current.CancellationToken);

        Assert.Equal(0L, (long)database.Scripts[0].Values[0]);
    }
}
