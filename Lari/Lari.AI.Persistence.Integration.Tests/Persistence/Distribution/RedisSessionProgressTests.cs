using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Distribution.Redis.Conversations;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Runtime.Conversations.Publishing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The session progress tracker with the Redis store against a real Redis: two trackers (two replicas) share the jobs of a conversation, the
/// newer report of a job wins, a removal reaches both, a tenant does not see another's jobs, and an entry whose end has passed is gone.
/// Skipped when Redis is not reachable.
/// </summary>
public sealed class RedisSessionProgressTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;

    public async ValueTask InitializeAsync() => _redis = await IntegrationInfrastructure.TryConnectRedisAsync();

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IConnectionMultiplexer Redis
    {
        get
        {
            if (_redis is null)
            {
                Assert.Skip("Redis is not reachable.");
            }

            return _redis!;
        }
    }

    private SessionProgressTracker Replica(TimeProvider? clock = null)
        => new(clock, new RedisSessionProgressStore(Redis, clock));

    private static string Tenant() => "it-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task AReplicaSeesTheJobsAnotherReplicaReported()
    {
        var (first, second) = (Replica(), Replica());
        var tenant = Tenant();
        var session = Guid.NewGuid();

        await first.SetAsync(tenant, session, new MediaJobProgress("job-1", "voice", 10), Ct);
        await second.SetAsync(tenant, session, new MediaJobProgress("job-2", "lipsync", 40, "working"), Ct);

        // Neither process holds the other's job in memory: it comes from Redis.
        Assert.Equal(["job-1"], first.Snapshot(tenant, session).Select(update => update.Progress.JobId));
        var seenByFirst = await first.SnapshotAsync(tenant, session, Ct);
        var seenBySecond = await second.SnapshotAsync(tenant, session, Ct);
        Assert.Equal(["job-1", "job-2"], seenByFirst.Select(update => update.Progress.JobId).Order());
        Assert.Equal(seenByFirst.Select(update => update.Revision), seenBySecond.Select(update => update.Revision));
        Assert.Equal("working", seenBySecond.Single(update => update.Progress.JobId == "job-2").Progress.Message);
    }

    [Fact]
    public async Task TheNewerReportOfAJobWinsAcrossReplicas()
    {
        var (first, second) = (Replica(), Replica());
        var tenant = Tenant();
        var session = Guid.NewGuid();

        await first.SetAsync(tenant, session, new MediaJobProgress("job-1", "voice", 10), Ct);
        await Task.Delay(5, Ct);
        await second.SetAsync(tenant, session, new MediaJobProgress("job-1", "voice", 80), Ct);

        var seen = Assert.Single(await first.SnapshotAsync(tenant, session, Ct));
        Assert.Equal(80, seen.Progress.Percent);
    }

    [Fact]
    public async Task ARemovalOnOneReplicaReachesTheOthers_AndATenantDoesNotSeeAnothersJobs()
    {
        var (first, second) = (Replica(), Replica());
        var tenant = Tenant();
        var session = Guid.NewGuid();
        await first.SetAsync(tenant, session, new MediaJobProgress("job-1", "voice", 10), Ct);

        Assert.Empty(await second.SnapshotAsync(Tenant(), session, Ct));
        Assert.Single(await second.SnapshotAsync(tenant, session, Ct));

        await first.RemoveAsync(tenant, session, "job-1", Ct);
        Assert.Empty(await second.SnapshotAsync(tenant, session, Ct));
    }

    [Fact]
    public async Task AnEntryWhoseEndHasPassedIsGone()
    {
        var store = new RedisSessionProgressStore(Redis);
        var tenant = Tenant();
        var session = Guid.NewGuid();
        var update = new MediaJobProgressUpdate(new MediaJobProgress("job-1", "voice", 10), 1, DateTimeOffset.UtcNow);

        await store.SetAsync(tenant, session, update, DateTimeOffset.UtcNow.AddMinutes(5), Ct);
        await store.SetAsync(tenant, session, update with { Progress = update.Progress with { JobId = "job-ended" } }, DateTimeOffset.UtcNow.AddMinutes(-1), Ct);

        Assert.Equal(["job-1"], (await store.ListAsync(tenant, session, Ct)).Select(entry => entry.Progress.JobId));
        // The ended entry was removed by the read; a hash left with one entry keeps the time of the longer one.
        var ttl = await Redis.GetDatabase().KeyTimeToLiveAsync($"lari:session:progress:{tenant}:{session:N}");
        Assert.InRange(ttl!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task TheRedisDistributionRegistersTheStoreAsThePort()
    {
        _ = Redis;
        var services = new ServiceCollection();
        services.AddLariRedisDistribution(IntegrationInfrastructure.RedisConnection);
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<RedisSessionProgressStore>(provider.GetRequiredService<ISessionProgressStore>());
    }
}
