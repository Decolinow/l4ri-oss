using System.Net;
using Lari.AI.Core.Status.Domain;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Hosting.Status.Tests;

/// <summary>
/// How the Redis card gets <c>INFO</c>: through its own admin-enabled connection built from the host's connection string (StackExchange.Redis
/// refuses <c>INFO</c> on a connection without <c>AllowAdmin</c>), created lazily, retried after a failure and disposed with the source.
/// </summary>
public sealed class RedisStorageStatisticsConnectionTests
{
    private static readonly EndPoint Endpoint = new DnsEndPoint("redis.invalid", 6379);

    private static Mock<IConnectionMultiplexer> Multiplexer(string info)
    {
        var server = new Mock<IServer>();
        server.SetupGet(s => s.IsConnected).Returns(true);
        server.SetupGet(s => s.IsReplica).Returns(false);
        server.Setup(s => s.InfoRawAsync(It.IsAny<RedisValue>(), It.IsAny<CommandFlags>())).ReturnsAsync(info);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns([Endpoint]);
        multiplexer.Setup(m => m.GetServer(Endpoint, It.IsAny<object>())).Returns(server.Object);
        return multiplexer;
    }

    private static Task<StorageSourceStatistics> Collect(RedisStorageStatisticsSource source)
        => source.CollectAsync(
            new StorageStatisticsContext("default", true, DateTimeOffset.UtcNow, new StatusThresholds()),
            CancellationToken.None).AsTask();

    [Fact]
    public async Task TheDedicatedConnection_IsAdminEnabled_AndKeepsTheHostsEndpointAndPassword()
    {
        ConfigurationOptions? seen = null;
        var multiplexer = Multiplexer("used_memory:1048576\r\nmaxmemory:2097152\r\n# Keyspace\r\ndb0:keys=5,expires=0\r\n");
        using var source = RedisStorageStatisticsSource.FromConnector(
            "redis.invalid:6379,password=s3cret,ssl=true,abortConnect=true",
            options =>
            {
                seen = options;
                return Task.FromResult(multiplexer.Object);
            });

        var card = await Collect(source);

        Assert.NotNull(seen);
        Assert.True(seen!.AllowAdmin);
        Assert.False(seen.AbortOnConnectFail);
        Assert.Equal("s3cret", seen.Password);
        Assert.True(seen.Ssl);
        Assert.Contains(seen.EndPoints, endpoint => endpoint is DnsEndPoint dns && dns.Host == "redis.invalid");
        Assert.Equal(StorageSourceState.Ok, card.State);
        Assert.Equal(1048576, card.Limit!.Used);
        Assert.Equal(2097152, card.Limit.Max);
        Assert.Contains(card.Totals, metric => metric.Key == "keys" && metric.Value == 5);
    }

    [Fact]
    public async Task TheConnectionIsCreatedOnceAndDisposedWithTheSource()
    {
        var created = 0;
        var multiplexer = Multiplexer("used_memory:10\r\n");
        var source = RedisStorageStatisticsSource.FromConnector("redis.invalid:6379", _ =>
        {
            Interlocked.Increment(ref created);
            return Task.FromResult(multiplexer.Object);
        });

        await Collect(source);
        await Collect(source);
        source.Dispose();

        Assert.Equal(1, created);
        multiplexer.Verify(m => m.Dispose(), Times.Once);
    }

    [Fact]
    public async Task AFailedConnection_GivesAnUnavailableCardWithoutTheMessage_AndTheNextCollectionRetries()
    {
        var attempts = 0;
        var multiplexer = Multiplexer("used_memory:10\r\n");
        using var source = RedisStorageStatisticsSource.FromConnector("redis.invalid:6379,password=s3cret", _ =>
        {
            return ++attempts == 1
                ? Task.FromException<IConnectionMultiplexer>(new InvalidOperationException("redis.invalid:6379 password=s3cret"))
                : Task.FromResult(multiplexer.Object);
        });

        var failed = await Collect(source);
        var recovered = await Collect(source);

        Assert.Equal(StorageSourceState.Unavailable, failed.State);
        Assert.Equal(StatusSeverity.Red, failed.Severity);
        Assert.DoesNotContain("s3cret", failed.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("redis.invalid", failed.Note, StringComparison.Ordinal);
        Assert.Equal(StorageSourceState.Ok, recovered.State);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task AnInfoCommandThatTheServerRefuses_IsAnUnavailableCard_NotACrash()
    {
        var server = new Mock<IServer>();
        server.SetupGet(s => s.IsConnected).Returns(true);
        server.Setup(s => s.InfoRawAsync(It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisCommandException("This operation is not available unless admin mode is enabled: INFO"));
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns([Endpoint]);
        multiplexer.Setup(m => m.GetServer(Endpoint, It.IsAny<object>())).Returns(server.Object);
        using var source = RedisStorageStatisticsSource.FromConnector("redis.invalid:6379", _ => Task.FromResult(multiplexer.Object));

        var card = await Collect(source);

        Assert.Equal(StorageSourceState.Unavailable, card.State);
        Assert.Contains("RedisCommandException", card.Note, StringComparison.Ordinal);
    }
}
