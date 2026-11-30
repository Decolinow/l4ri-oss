using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Hosting.Status;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The Redis card of the Storage and health view against a real Redis: <c>INFO</c> is an admin command for StackExchange.Redis, so the card
/// reads it through its own connection, built by <see cref="StatusHealthRegistration.AddLariStatusHealthChecks"/> from the same connection
/// string, while the shared connection of the host stays without admin mode. Needs Redis (Docker through
/// <c>LARI_TEST_INFRA_MODE=testcontainers</c>, or <c>LARI_TEST_REDIS</c>); skipped otherwise.
/// </summary>
public sealed class RedisStorageStatisticsCardTests
{
    [Fact]
    public async Task TheCard_ReturnsMemoryMaxMemoryAndKeys_WhileTheSharedConnectionStaysWithoutAdminMode()
    {
        if (!IntegrationInfrastructure.IsRedisConfigured)
        {
            Assert.Skip("Redis is not configured: set LARI_TEST_REDIS or use LARI_TEST_INFRA_MODE=testcontainers.");
        }

        var connectionString = IntegrationInfrastructure.RedisConnection;
        await using var shared = await ConnectionMultiplexer.ConnectAsync(connectionString);
        var key = "lari:test:status-card:" + Guid.NewGuid().ToString("N");
        await shared.GetDatabase().StringSetAsync(key, "x", TimeSpan.FromMinutes(1));
        try
        {
            // What broke the card: the shared connection refuses INFO, so the card must not depend on it.
            await Assert.ThrowsAsync<RedisCommandException>(async () => await shared.GetDatabase().ExecuteAsync("INFO"));

            var services = new ServiceCollection();
            services.AddLariStatusHealthChecks(new ConfigurationBuilder()
                .AddInMemoryCollection([new("ConnectionStrings:Redis", connectionString)])
                .Build());
            await using var provider = services.BuildServiceProvider();
            var source = provider.GetServices<IStorageStatisticsSource>().Single(candidate => candidate.Key == "redis");

            var card = await source.CollectAsync(
                new StorageStatisticsContext("default", true, DateTimeOffset.UtcNow, new StatusThresholds()),
                TestContext.Current.CancellationToken);

            Assert.Equal(StorageSourceState.Ok, card.State);
            Assert.Contains(card.Totals, metric => metric.Key == "usedMemory" && metric.Value > 0);
            Assert.Contains(card.Totals, metric => metric.Key == "keys" && metric.Value >= 1);
            // maxmemory is reported either as a limit (when the server sets one) or as the "no maxmemory" note.
            Assert.True(card.Limit is { Max: > 0 } || !string.IsNullOrEmpty(card.Note));
        }
        finally
        {
            await shared.GetDatabase().KeyDeleteAsync(key);
        }
    }
}
